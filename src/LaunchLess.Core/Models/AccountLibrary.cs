namespace LaunchLess.Desktop.Models;

public sealed record AccountLibraryGame(string Id, string Title, string LaunchUri, long? PlaytimeSeconds = null,
    DateTimeOffset? LastPlayedAtUtc = null, string? CoverUrl = null, string? InstallDirectory = null,
    string? ProviderNamespace = null, string? CatalogItemId = null, string? ManagedBy = null, string? BackgroundUrl = null,
    CopyEvidenceKind? EvidenceKind = null);
public sealed record AccountLibrarySnapshot(string Provider, string AccountId, string DisplayName, IReadOnlyList<AccountLibraryGame> Games);
public sealed record AccountLibraryReport(int Added, int Linked, int Updated, int Total);
