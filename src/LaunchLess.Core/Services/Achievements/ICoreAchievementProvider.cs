using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;

namespace LaunchLess.Core.Services.Achievements;

/// <summary>
/// Typed failure raised by cross-platform achievement providers so sync orchestration can classify retries and reconnects.
/// </summary>
public sealed class CoreAchievementProviderException(
    AchievementSyncFailureKind kind,
    string message,
    Exception? innerException = null,
    TimeSpan? retryAfter = null) : Exception(message, innerException)
{
    public AchievementSyncFailureKind Kind { get; } = kind;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Reads catalog + progress for a library <see cref="GameCopy"/>.
/// </summary>
public interface ICoreAchievementProvider
{
    string Provider { get; }
    bool CanHandle(GameCopy copy);
    Task<AchievementSyncSnapshot> ReadAsync(GameCopy copy, CancellationToken ct = default);
}

/// <summary>
/// Target-based provider contract supporting multi-mode providers (e.g., RetroAchievements Softcore/Hardcore) and plugins.
/// </summary>
public interface ICoreAchievementTargetProvider
{
    string Provider { get; }
    Task<AchievementCatalogSnapshot> ReadCatalogAsync(AchievementSyncContext context, CancellationToken ct = default);
    Task<AchievementProgressSnapshot> ReadProgressAsync(AchievementSyncContext context, AchievementCatalogSnapshot catalog, CancellationToken ct = default);
}

public interface ICoreAchievementTitleDiscoverySource
{
    string Provider { get; }
    Task<IReadOnlyList<AchievementTarget>> DiscoverTitlesAsync(AchievementAccount account, CancellationToken ct = default);
}

public interface ICoreAchievementIdentityService
{
    string Provider { get; }
    Task<AchievementAccount> ValidateIdentityAsync(CancellationToken ct = default);
    Task DisconnectAsync(CancellationToken ct = default);
}

public static class CoreAchievementProviders
{
    public static bool SupportsStoreAchievements(string? store) =>
        store is "Steam" or "Epic" or "GOG" or "EA" or "Ubisoft" or "Xbox";
}
