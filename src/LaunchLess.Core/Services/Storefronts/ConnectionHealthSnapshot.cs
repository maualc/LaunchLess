using LaunchLess.Desktop.Models;

namespace LaunchLess.Desktop.Services.Storefronts;

public enum ConnectionHealthState
{
    Connected,
    LocalOnly,
    Syncing,
    ReconnectRequired,
    Offline,
    Partial,
    RecoverableError,
    NotConfigured
}

public sealed record ProviderCopyCounts(
    int InstalledCount,
    int AccountLibraryCount,
    int RetiredCount);

public sealed record ProviderSyncAttemptInfo(
    DateTimeOffset? LastAttemptAtUtc,
    string? LastState,
    string? LastErrorCategory);

public sealed record ConnectionHealthSnapshot(
    string ProviderId,
    ConnectionHealthState HealthState,
    string? AccountLabel,
    DateTimeOffset? LastValidSyncAtUtc,
    DateTimeOffset? LastAttemptAtUtc,
    string? LastErrorMessage,
    int InstalledCount,
    int AccountLibraryCount,
    int RetiredCount,
    bool PreservedStaleInventory);

public static class ConnectionHealthSnapshotBuilder
{
    public static ConnectionHealthSnapshot Build(
        string providerId,
        bool accountLibraryAvailable,
        bool connected,
        bool needsReconnect,
        bool isSyncing,
        AccountLibrarySummary library,
        ProviderCopyCounts counts,
        ProviderSyncAttemptInfo? lastAttempt = null,
        string? lastErrorMessage = null)
    {
        var accountLibraryCount = Math.Max(counts.AccountLibraryCount, library.ImportedGameCount);
        var lastValidSync = library.LastSuccessfulSyncUtc;
        var lastAttemptUtc = lastAttempt?.LastAttemptAtUtc ?? lastValidSync;
        var errorCategory = lastAttempt?.LastErrorCategory;
        var failedAfterValidSync = lastAttempt is { LastAttemptAtUtc: { } attemptUtc }
            && string.Equals(lastAttempt.LastState, "Failed", StringComparison.OrdinalIgnoreCase)
            && (lastValidSync is null || attemptUtc >= lastValidSync);

        ConnectionHealthState state;
        if (!accountLibraryAvailable)
        {
            state = counts.InstalledCount > 0
                ? ConnectionHealthState.LocalOnly
                : ConnectionHealthState.NotConfigured;
        }
        else if (isSyncing)
        {
            state = ConnectionHealthState.Syncing;
        }
        else if (needsReconnect || string.Equals(errorCategory, "Authentication", StringComparison.OrdinalIgnoreCase))
        {
            state = ConnectionHealthState.ReconnectRequired;
        }
        else if (failedAfterValidSync && string.Equals(errorCategory, "Network", StringComparison.OrdinalIgnoreCase))
        {
            state = ConnectionHealthState.Offline;
        }
        else if (failedAfterValidSync && string.Equals(lastAttempt?.LastState, "Partial", StringComparison.OrdinalIgnoreCase))
        {
            state = ConnectionHealthState.Partial;
        }
        else if (failedAfterValidSync || !string.IsNullOrWhiteSpace(lastErrorMessage))
        {
            state = ConnectionHealthState.RecoverableError;
        }
        else if (connected)
        {
            state = ConnectionHealthState.Connected;
        }
        else if (counts.InstalledCount > 0 || accountLibraryCount > 0)
        {
            state = ConnectionHealthState.LocalOnly;
        }
        else
        {
            state = ConnectionHealthState.NotConfigured;
        }

        // Critical invariant: a network or expired-session error NEVER clears LastValidSyncAtUtc
        // and NEVER zeroes AccountLibraryCount; instead it marks PreservedStaleInventory = true.
        var preservedStale = accountLibraryCount > 0
            && state is ConnectionHealthState.ReconnectRequired
                or ConnectionHealthState.Offline
                or ConnectionHealthState.Partial
                or ConnectionHealthState.RecoverableError;

        var accountLabel = connected || needsReconnect ? library.DisplayName : null;
        return new ConnectionHealthSnapshot(
            ProviderId: providerId,
            HealthState: state,
            AccountLabel: accountLabel,
            LastValidSyncAtUtc: lastValidSync,
            LastAttemptAtUtc: lastAttemptUtc,
            LastErrorMessage: string.IsNullOrWhiteSpace(lastErrorMessage) ? errorCategory : lastErrorMessage,
            InstalledCount: counts.InstalledCount,
            AccountLibraryCount: accountLibraryCount,
            RetiredCount: counts.RetiredCount,
            PreservedStaleInventory: preservedStale);
    }
}
