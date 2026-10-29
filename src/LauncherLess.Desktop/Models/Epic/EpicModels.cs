namespace LauncherLess.Desktop.Models.Epic;

// Deliberately not a record: a session must never stringify its credentials.
public sealed class EpicSession
{
    public required string AccountId { get; init; }
    public required string DisplayName { get; init; }
    public required string AccessToken { get; init; }
    public required string RefreshToken { get; init; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public DateTimeOffset? RefreshExpiresAtUtc { get; init; }
    public override string ToString() => "EpicSession [protected credentials]";
}

public sealed record EpicLibraryItem(string Namespace, string CatalogItemId, string AppName, string SandboxType, string? Title)
{
    public string Identity => $"{Namespace}:{CatalogItemId}:{AppName}";
}

public enum EpicFailure { Authentication, Permission, RateLimited, Service, Protocol, Storage }

public sealed class EpicApiException(EpicFailure failure, string message) : Exception(message)
{
    public EpicFailure Failure { get; } = failure;
    public string? OperationId { get; internal set; }
    public bool IsTransient { get; internal set; }
}

public sealed record EpicAuthenticationResult(EpicSession Session, IReadOnlyList<EpicLibraryItem> Items);

public sealed record EpicCatalogItem(string Title, IReadOnlyList<string> Categories, bool IsAddon, string? ManagedBy,
    IReadOnlyList<EpicImage> Images, string? Description = null, string? ReleaseDate = null,
    IReadOnlyList<string>? Genres = null, string? Developer = null, string? Publisher = null, Services.ControllerSupport ControllerSupport = Services.ControllerSupport.Unknown);
public sealed record EpicStoreMetadata(string? Description = null, string? ReleaseDate = null,
    IReadOnlyList<string>? Genres = null, string? Developer = null, string? Publisher = null, Services.ControllerSupport ControllerSupport = Services.ControllerSupport.Unknown);
public sealed record EpicImage(string Type, string Url, int Width = 0, int Height = 0);
public sealed record EpicOwnedGame(EpicLibraryItem Item, string Title, string? ManagedBy, EpicCatalogItem? Catalog = null);
public sealed record EpicInstalledScan(IReadOnlyList<InstalledGameImport> Games, bool IsComplete, int PendingManifests = 0);
public sealed record EpicLibrarySnapshot(string AccountId, IReadOnlyList<EpicLibraryItem> AllItems, IReadOnlyList<EpicOwnedGame> Games,
    EpicInstalledScan Installed, int Excluded, int Pending, bool OnlyInstalled = false);
public sealed record EpicSyncReport(int TotalItems, int Added, int Updated, int Linked, int Installed, int Excluded, int Pending, bool InstallationComplete,
    int PlaytimeUpdated = 0, int MediaUpdated = 0, int EnrichmentPending = 0, int PlaytimeUnavailable = 0, int MetadataUpdated = 0);
public sealed record EpicAccount(long Id, string ExternalId, string DisplayName, DateTimeOffset? LastSyncUtc);
public sealed record EpicMediaUpdate(EpicLibraryItem Item, string? CoverUrl, string? BackgroundUrl, string? CoverPath, string? BackgroundPath);
public sealed record EpicEnrichmentResult(int PlaytimeUpdated, int MediaUpdated, int Pending, int PlaytimeUnavailable = 0);
