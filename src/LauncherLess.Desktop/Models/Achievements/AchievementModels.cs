namespace LauncherLess.Desktop.Models.Achievements;

public sealed record AchievementAccount(string Provider, string ExternalAccountId, string DisplayName);

public sealed record AchievementDefinition(
    string ExternalId,
    string? SetId,
    string LockedName,
    string UnlockedName,
    string LockedDescription,
    string UnlockedDescription,
    string? LockedIconUrl,
    string? UnlockedIconUrl,
    bool IsSecret,
    bool IsBase,
    int? ExperiencePoints = null,
    string? Tier = null,
    double? RarityPercent = null,
    int? ScoreValue = null,
    string? ScoreUnit = null);

public sealed record AchievementPlayerState(
    string ExternalId,
    string? SetId,
    string State,
    long? Progress,
    long? ProgressTarget,
    DateTimeOffset? UnlockedAtUtc);

public sealed record AchievementAward(string? SetId, string AwardType, DateTimeOffset? UnlockedAtUtc);

public sealed record AchievementCatalogSnapshot(
    string Provider,
    string ScopeId,
    string Locale,
    IReadOnlyList<AchievementDefinition> Definitions,
    bool IsComplete,
    DateTimeOffset ObservedAtUtc,
    string Status = "Supported",
    string SetRole = "Main",
    bool IsOfficialSet = true,
    bool EligibleForCompletion = true);

public sealed record AchievementProgressSnapshot(
    string Provider,
    string ScopeId,
    AchievementAccount Account,
    IReadOnlyList<AchievementPlayerState> States,
    IReadOnlyList<AchievementAward> Awards,
    bool IsComplete,
    string Status,
    DateTimeOffset ObservedAtUtc,
    bool AwardsComplete = false,
    string Mode = AchievementMode.Default);

public sealed record AchievementSyncSnapshot(
    AchievementCatalogSnapshot Catalog,
    AchievementProgressSnapshot Progress,
    AchievementTarget? Target = null,
    long ExpectedConnectionRevision = 0);

/// <summary>
/// Stable identity for an achievement-bearing title. It is deliberately independent
/// of GameCopy so a remote history entry or an emulator title need not be in the library.
/// </summary>
public sealed record AchievementTarget(
    string Provider,
    string ExternalTitleId,
    string ScopeId,
    string PlatformVariant = "",
    string? Title = null,
    long? GameId = null,
    long? GameCopyId = null,
    long AssociationRevision = 0,
    string SourceKind = "Remote",
    string SetRole = "Main",
    bool IsOfficialSet = true,
    bool EligibleForCompletion = true);

/// <summary>A point-in-time provider identity passed to a connector for one read.</summary>
public sealed record AchievementSyncContext(
    AchievementTarget Target,
    AchievementAccount Account,
    long InternalAccountId,
    long ConnectionRevision,
    string Mode = AchievementMode.Default,
    string Locale = "",
    GameCopy? LegacyCopy = null);

[Flags]
public enum AchievementProviderCapabilities
{
    None = 0,
    DiscoverHistory = 1,
    ReadCatalog = 2,
    ReadProgress = 4,
    IncrementalProgress = 8,
    ImportFile = 16,
    ObserveLocalFiles = 32,
    LinkTitles = 64
}

public enum AchievementProviderImplementation
{
    Implemented,
    Experimental,
    Planned,
    Blocked
}

public sealed record AchievementProviderDescriptor(
    string Id,
    string Name,
    string Category,
    AchievementProviderCapabilities Capabilities,
    string[] AuthenticationMethods,
    string[] Modes,
    string SourceKind,
    AchievementProviderImplementation Implementation,
    bool RequiresExplicitOptIn = false,
    int DefaultConcurrency = 1,
    int CatalogCacheDays = 7,
    int ProgressCacheHours = 24,
    string[]? AssociationTypes = null);

public static class AchievementMode
{
    public const string Default = "Default";
    public const string Softcore = "Softcore";
    public const string Hardcore = "Hardcore";

    public static bool IsValid(string? mode) => mode is Default or Softcore or Hardcore;
}

public enum AchievementSyncFailureKind
{
    Authentication,
    Permission,
    Network,
    RateLimited,
    ServiceUnavailable,
    Protocol,
    Association,
    Storage,
    Canceled,
    Unknown
}

public sealed record AchievementSyncSummary(int Definitions, int Unlocked, int Awards, bool CatalogComplete, bool ProgressComplete, string Status);
public sealed record AchievementSyncQueueProgress(int Finished, int Total, string Item, string Outcome);
public sealed record AchievementBatchSummary(int Total, int Updated, int Cached, int Unsupported, int NotExposed, int Failed,
    AchievementSyncFailureKind? FailureKind = null);

public sealed record AchievementCopyView(
    string Provider,
    string Status,
    string AccountName,
    string? AccountId,
    DateTimeOffset? LastSyncedAtUtc,
    bool IsLegacy,
    IReadOnlyList<LauncherLess.Desktop.Models.GameAchievement> Achievements,
    bool IsConnected = false,
    bool CatalogComplete = false,
    bool ProgressComplete = false,
    IReadOnlyList<AchievementAward>? Awards = null);

public sealed record AchievementTitleHistoryItem(
    string Provider,
    string ExternalTitleId,
    string PlatformVariant,
    string Title,
    string SourceKind,
    string AccountId,
    string AccountName,
    DateTimeOffset? LastObservedAtUtc,
    string Status,
    int Unlocked,
    int Total,
    double Percent,
    long? GameId,
    long? GameCopyId,
    bool IsOwned = false,
    bool IsInstalled = false)
{
    public string ProgressLabel => Total <= 0 ? "Sin progreso expuesto"
        : Percent < 0 ? $"{Unlocked} / {Total} · progreso parcial" : $"{Unlocked} / {Total} · {Percent:0}%";
    public string AssociationLabel => GameId is null && GameCopyId is null ? "Sin juego local vinculado" : "Vinculado a un juego local";
    public string LibraryStatusLabel => IsOwned ? "Propiedad confirmada" : IsInstalled ? "Instalación confirmada" : "Historial; propiedad e instalación sin verificar";
}

public static class AchievementState
{
    public const string Unknown = "Unknown";
    public const string Locked = "Locked";
    public const string Unlocked = "Unlocked";
}
