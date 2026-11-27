using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Desktop.Services.Achievements;

public sealed class AchievementProviderException(AchievementSyncFailureKind kind, string message,
    Exception? innerException = null, TimeSpan? retryAfter = null) : Exception(message, innerException)
{
    public AchievementSyncFailureKind Kind { get; } = kind;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Provider-neutral contracts. Connectors translate a provider's protocol into snapshots;
/// they never write SQL or update a view model.
/// </summary>
public interface IAchievementCatalogSource
{
    string Provider { get; }
    Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct);
}

public interface IAchievementProgressSource
{
    string Provider { get; }
    Task<AchievementProgressSnapshot> ReadProgressAsync(AchievementSyncContext context,
        AchievementCatalogSnapshot catalog, CancellationToken ct);
}

public interface IAchievementTargetProvider : IAchievementCatalogSource, IAchievementProgressSource
{
    new string Provider { get; }
}

public interface IAchievementTitleDiscoverySource
{
    string Provider { get; }
    Task<IReadOnlyList<AchievementTarget>> DiscoverTitlesAsync(AchievementAccount account, CancellationToken ct);
}

public interface IAchievementIdentityService
{
    string Provider { get; }
    Task<AchievementAccount> ValidateIdentityAsync(CancellationToken ct);
    Task DisconnectAsync(CancellationToken ct);
}

public interface IAchievementReadService
{
    Task<AchievementCopyView> GetCopyViewAsync(long gameCopyId, string mode = AchievementMode.Default, CancellationToken ct = default);
    Task<AchievementCopyView> GetTitleViewAsync(string provider, string externalTitleId, string platformVariant,
        string mode = AchievementMode.Default, CancellationToken ct = default);
    Task<Dictionary<long, (int Unlocked, int Total, double Percent)>> GetCardSummariesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<AchievementTitleHistoryItem>> GetTitleHistoryAsync(string? provider = null,
        string mode = AchievementMode.Default, CancellationToken ct = default);
}

public sealed class LibraryAchievementReadService(LibraryStore store) : IAchievementReadService
{
    public Task<AchievementCopyView> GetCopyViewAsync(long gameCopyId, string mode = AchievementMode.Default, CancellationToken ct = default) =>
        store.GetAchievementViewAsync(gameCopyId, mode, ct);
    public Task<AchievementCopyView> GetTitleViewAsync(string provider, string externalTitleId, string platformVariant,
        string mode = AchievementMode.Default, CancellationToken ct = default) =>
        store.GetAchievementTitleViewAsync(provider, externalTitleId, platformVariant, mode, ct);
    public Task<Dictionary<long, (int Unlocked, int Total, double Percent)>> GetCardSummariesAsync(CancellationToken ct = default) =>
        store.GetAchievementCardSummariesAsync(ct);
    public Task<IReadOnlyList<AchievementTitleHistoryItem>> GetTitleHistoryAsync(string? provider = null,
        string mode = AchievementMode.Default, CancellationToken ct = default) =>
        store.GetAchievementTitleHistoryAsync(provider, mode, ct);
}

/// <summary>
/// Registry of achievement identities and capabilities. Storefront capabilities remain in
/// ConnectionProviderRegistry because many achievement sources are not stores.
/// </summary>
public sealed class AchievementProviderRegistry
{
    public static bool SupportsStoreAchievements(string? store) =>
        store is "Steam" or "Epic" or "GOG" or "EA" or "Ubisoft";

    private static readonly AchievementProviderDescriptor[] Definitions =
    [
        Remote("Steam", "Steam", AchievementProviderImplementation.Implemented, "OAuth/web session", "Default", "AppID"),
        Remote("Epic", "Epic Games", AchievementProviderImplementation.Implemented, "Epic session", "Default", "Namespace"),
        Remote("GOG", "GOG", AchievementProviderImplementation.Implemented, "Existing GOG session", "Default", "Client ID"),
        new("RetroAchievements", "RetroAchievements", "Remote",
            AchievementProviderCapabilities.ReadCatalog | AchievementProviderCapabilities.ReadProgress |
            AchievementProviderCapabilities.DiscoverHistory | AchievementProviderCapabilities.LinkTitles,
            ["Username + Web API key"], ["Softcore", "Hardcore"], "Remote", AchievementProviderImplementation.Implemented,
            AssociationTypes: ["Game ID", "System", "Set"]),
        Remote("Xbox", "Xbox", AchievementProviderImplementation.Planned, "Microsoft OAuth + XSTS", "Default", "Title ID", "Platform"),
        Remote("PlayStationNetwork", "PlayStation Network", AchievementProviderImplementation.Experimental, "PSN session", "Default", "Trophy set", "Platform"),
        Remote("Battle.net", "Battle.net", AchievementProviderImplementation.Planned, "Battle.net profile", "Default", "Product", "Region", "Character"),
        Remote("EA", "EA", AchievementProviderImplementation.Implemented, "EA session", "Default", "Product", "Set"),
        Remote("Ubisoft", "Ubisoft Connect", AchievementProviderImplementation.Implemented, "Ubisoft session", "Default", "Space ID"),
        Remote("GameJolt", "Game Jolt", AchievementProviderImplementation.Experimental, "Game Jolt session", "Default", "Game ID"),
        Remote("Riot", "Riot Games", AchievementProviderImplementation.Experimental, "Riot developer API", "Default", "PUUID", "Region", "Challenge"),
        Local("RPCS3", "RPCS3", AchievementProviderImplementation.Planned, "PS3 profile", "Title ID"),
        Local("ShadPS4", "ShadPS4", AchievementProviderImplementation.Planned, "PS4 profile", "Title ID"),
        Local("Xenia", "Xenia", AchievementProviderImplementation.Planned, "Xbox 360 profile", "Title ID"),
        Remote("FinalFantasyXIV", "Final Fantasy XIV", AchievementProviderImplementation.Experimental, "Lodestone character", "Default", "Character ID"),
        new("GuildWars2", "Guild Wars 2", "Remote",
            AchievementProviderCapabilities.DiscoverHistory | AchievementProviderCapabilities.ReadCatalog |
            AchievementProviderCapabilities.ReadProgress | AchievementProviderCapabilities.LinkTitles,
            ["ArenaNet API key (account + progression)"], ["Default"], "Remote", AchievementProviderImplementation.Implemented,
            AssociationTypes: ["Account", "Achievement ID"]),
        Remote("Hypixel", "Hypixel", AchievementProviderImplementation.Experimental, "Public player profile", "Default", "Player", "Challenge"),
        Import("HoYoverse", "HoYoverse", AchievementProviderImplementation.Planned, "Versioned tracker export", "Game", "Account"),
        Remote("Exophase", "Exophase", AchievementProviderImplementation.Experimental, "Public profile", "Default", "Platform", "Title"),
        Import("Manual", "Manual tracking", AchievementProviderImplementation.Planned, "Local profile", "Game", "Catalog")
    ];

    private readonly HashSet<string> _implemented;

    public AchievementProviderRegistry(IEnumerable<IAchievementProvider>? legacyProviders = null,
        IEnumerable<IAchievementTargetProvider>? targetProviders = null)
    {
        _implemented = (legacyProviders ?? []).Select(provider => provider.Provider)
            .Concat((targetProviders ?? []).Select(provider => provider.Provider))
            .ToHashSet(StringComparer.Ordinal);
    }

    public IReadOnlyList<AchievementProviderDescriptor> GetAll() => Definitions;

    public AchievementProviderDescriptor? Get(string provider) =>
        Definitions.FirstOrDefault(item => string.Equals(item.Id, provider, StringComparison.Ordinal));

    public bool IsAvailable(string provider) => _implemented.Contains(provider);

    public bool IsEnabled(string provider, IReadOnlySet<string>? explicitOptIns = null)
    {
        var descriptor = Get(provider);
        return descriptor is not null && IsAvailable(provider)
            && (!descriptor.RequiresExplicitOptIn || explicitOptIns?.Contains(provider) == true);
    }

    private static AchievementProviderDescriptor Remote(string id, string name,
        AchievementProviderImplementation implementation, string auth, string mode, params string[] association) =>
        new(id, name, "Remote", AchievementProviderCapabilities.ReadCatalog | AchievementProviderCapabilities.ReadProgress |
            AchievementProviderCapabilities.LinkTitles, [auth], [mode], "Remote", implementation,
            RequiresExplicitOptIn: implementation == AchievementProviderImplementation.Experimental,
            AssociationTypes: association);

    private static AchievementProviderDescriptor Local(string id, string name,
        AchievementProviderImplementation implementation, string profile, params string[] association) =>
        new(id, name, "Emulator", AchievementProviderCapabilities.ReadCatalog | AchievementProviderCapabilities.ReadProgress |
            AchievementProviderCapabilities.ObserveLocalFiles | AchievementProviderCapabilities.LinkTitles,
            [profile], ["Default"], "LocalFiles", implementation, AssociationTypes: association);

    private static AchievementProviderDescriptor Import(string id, string name,
        AchievementProviderImplementation implementation, string auth, params string[] association) =>
        new(id, name, "Import", AchievementProviderCapabilities.ImportFile | AchievementProviderCapabilities.LinkTitles,
            [auth], ["Default"], "Import", implementation, AssociationTypes: association);
}
