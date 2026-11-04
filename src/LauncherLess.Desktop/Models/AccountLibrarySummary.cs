namespace LauncherLess.Desktop.Models;

public sealed record AccountLibrarySummary(
    bool HasImportedLibrary,
    bool IsActive,
    string? DisplayName,
    int ImportedGameCount,
    DateTimeOffset? LastSuccessfulSyncUtc);
