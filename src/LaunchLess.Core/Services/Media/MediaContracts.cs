namespace LaunchLess.Desktop.Services.Media;

internal static class PromotionalMediaProviders
{
    public static bool Contains(string provider) =>
        provider is "Steam" or "IGDB" or EpicStoreScreenshotProvider.ProviderName or BattleNetScreenshotProvider.ProviderName
            or XboxStoreMediaProvider.ProviderName;
}

public enum GameMediaKind { PromotionalScreenshot, Trailer, PersonalScreenshot, PersonalClip, Music }
public enum MediaStorageKind { Managed, ExternalReference }
public enum MediaAvailability { RemoteOnly, LocalReady, Missing, Unavailable }

public sealed record MediaCandidate(
    GameMediaKind Kind, string Provider, string ExternalProductId, string? ProviderMediaId,
    Uri? SourceUri, int SortOrder, string? DisplayName = null);

public sealed record MediaAsset(
    string Id, GameMediaKind Kind, MediaStorageKind StorageKind, string? LocalPath,
    Uri? SourceUri, string? ContentHash, string? MimeType, long? SizeBytes,
    int? Width, int? Height, long? DurationMilliseconds, DateTimeOffset CreatedAtUtc,
    MediaAvailability Availability, DateTimeOffset? FileCreatedAtUtc = null,
    DateTimeOffset? FileModifiedAtUtc = null);

public sealed record MediaWatchedFolder(long Id, string Path, bool IsEnabled,
    DateTimeOffset AddedAtUtc, DateTimeOffset? LastScannedAtUtc, string LastScanStatus);

public sealed record MediaCatalogExclusion(string Path, bool IsDirectory, DateTimeOffset AddedAtUtc);

public sealed record PersonalMediaGameOption(long Id, string Title, string? SteamAppId = null, long? SteamCopyId = null, string Platform = "Windows");

public sealed record PersonalMediaCatalogEntry(MediaAsset Asset, long? GameId, string? GameTitle,
    bool IsSuggestedAssociation, long? SuggestedGameId = null);

public sealed record PersonalMediaPage(IReadOnlyList<PersonalMediaCatalogEntry> Items, int TotalCount);

public sealed record PersonalMediaObservation(MediaAsset Asset, long? SuggestedGameId,
    long? AssociatedGameId = null, long? GameCopyId = null);

public sealed record PersonalMediaQuery(string Type = "all", long? GameId = null,
    DateTimeOffset? FromUtc = null, DateTimeOffset? ToUtc = null);

public sealed record GameMediaLink(
    long Id, long GameId, long? GameCopyId, string AssetId, string Provider,
    string ExternalProductId, string? ProviderMediaId, int SortOrder, bool IsPinned,
    long AssociationRevision);

public sealed record GameMediaEntry(GameMediaLink Link, MediaAsset Asset);
public sealed record MediaSourceBinding(string Provider, string ExternalProductId, long Revision, DateTimeOffset ConfirmedAtUtc);

public sealed record MediaQueryContext(
    string LibraryIdentity, long GameId, long? GameCopyId, string Provider,
    string ExternalProductId, long AssociationRevision);

public interface IGameMediaProvider
{
    Task<IReadOnlyList<MediaCandidate>> FindCandidatesAsync(MediaQueryContext context, CancellationToken cancellationToken);
}

public interface IMediaTransferService
{
    Task<MediaAsset> PrepareAsync(MediaCandidate candidate, CancellationToken cancellationToken);
    Task<MediaAsset> PrepareAsync(MediaCandidate candidate, MediaRequestTrigger trigger, CancellationToken cancellationToken);
}

public interface ILocalMediaIndexer
{
    Task<IReadOnlyList<MediaAsset>> IndexAsync(string directory, CancellationToken cancellationToken);
}

public interface IMediaPlaybackService
{
    Task PlayAsync(MediaAsset asset, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}
