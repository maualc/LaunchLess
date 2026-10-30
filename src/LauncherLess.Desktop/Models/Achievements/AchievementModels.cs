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
    double? RarityPercent = null);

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
    string Status = "Supported");

public sealed record AchievementProgressSnapshot(
    string Provider,
    string ScopeId,
    AchievementAccount Account,
    IReadOnlyList<AchievementPlayerState> States,
    IReadOnlyList<AchievementAward> Awards,
    bool IsComplete,
    string Status,
    DateTimeOffset ObservedAtUtc,
    bool AwardsComplete = false);

public sealed record AchievementSyncSnapshot(AchievementCatalogSnapshot Catalog, AchievementProgressSnapshot Progress);

public sealed record AchievementSyncSummary(int Definitions, int Unlocked, int Awards, bool CatalogComplete, bool ProgressComplete, string Status);
public sealed record AchievementSyncQueueProgress(int Finished, int Total, string Item, string Outcome);
public sealed record AchievementBatchSummary(int Total, int Updated, int Cached, int Unsupported, int NotExposed, int Failed);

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

public static class AchievementState
{
    public const string Unknown = "Unknown";
    public const string Locked = "Locked";
    public const string Unlocked = "Unlocked";
}
