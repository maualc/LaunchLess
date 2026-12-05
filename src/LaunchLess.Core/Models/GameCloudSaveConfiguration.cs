namespace LaunchLess.Desktop.Models;

public enum CloudSaveProviderKind
{
    None = 0,
    EpicLegendary = 1,
    GogGogdl = 2,
    LocalFolder = 3
}

public enum CloudSaveComparisonState
{
    NotConfigured = 0,
    UpToDate = 1,
    UploadNeeded = 2,
    DownloadNeeded = 3,
    Conflict = 4,
    Unavailable = 5
}

public enum CloudSaveResolution
{
    Skip = 0,
    KeepLocalUpload = 1,
    UseRemoteDownload = 2
}

public sealed record GameCloudSaveConfig(
    long GameId,
    CloudSaveProviderKind Provider = CloudSaveProviderKind.None,
    string RemoteSlotName = "",
    string LocalPathOverride = "",
    string TargetFolderRoot = "",
    bool AutoSyncBeforeLaunch = false,
    bool AutoSyncAfterExit = false,
    DateTimeOffset? LastSyncedAtUtc = null,
    long? LastRemoteTimestampUnix = null,
    string? LastBaseManifestHash = null,
    string LastSyncState = "Idle",
    string LastSyncSummary = "");

public sealed record GameCloudSaveHistoryEntry(
    string Id,
    long GameId,
    DateTimeOffset TimestampUtc,
    CloudSaveProviderKind Provider,
    string Action,
    string Direction,
    string ResultState,
    string? LocalSnapshotId,
    string Summary);

public sealed record CloudSaveSideSummary(
    DateTimeOffset? LatestModifiedUtc,
    int FileCount,
    long TotalBytes,
    string? ManifestHash,
    string LocationLabel);

public sealed record CloudSaveComparison(
    CloudSaveProviderKind Provider,
    CloudSaveComparisonState State,
    CloudSaveSideSummary Local,
    CloudSaveSideSummary Remote,
    IReadOnlyList<string> DifferingRelativePaths,
    string Summary,
    long? SuggestedRemoteTimestampUnix = null);

public sealed record CloudSaveSyncResult(
    bool Succeeded,
    CloudSaveComparisonState FinalState,
    string Direction,
    string? PreSyncSnapshotId,
    string Summary,
    DateTimeOffset CompletedAtUtc,
    long? UpdatedRemoteTimestampUnix = null,
    string? UpdatedBaseManifestHash = null);
