namespace LaunchLess.Desktop.Models.Emulation;

public sealed record EmulationSystemDefinition(
    string Key,
    string DisplayName,
    string ShortName,
    int RaConsoleId,
    IReadOnlyList<string> Extensions,
    IReadOnlyList<string> RetroArchCorePrefixes,
    bool SupportsOpticalDiscs = false,
    bool SupportsPureCSharpHash = true,
    string HashNotes = "");

public sealed record EmulatorProfile(
    long Id,
    string Name,
    string PresetKey,
    string ExecutablePath,
    string ArgumentsTemplate,
    string WorkingDirectory,
    string RetroArchCorePath,
    string SystemKey,
    bool IsAutoDetected,
    bool IsEnabled,
    DateTimeOffset UpdatedAtUtc);

public sealed record RomScanFolder(
    long Id,
    string FolderPath,
    string SystemKey,
    int RaConsoleId,
    long? EmulatorProfileId,
    bool IncludeSubfolders,
    string ExtensionsOverride,
    bool IsEnabled,
    DateTimeOffset? LastScannedAtUtc);

public static class RomHashStates
{
    public const string Pending = "Pending";
    public const string Hashed = "Hashed";
    public const string UnsupportedFormat = "UnsupportedFormat";
    public const string Error = "Error";
}

public static class RomRaMatchStates
{
    public const string Unmatched = "Unmatched";
    public const string AutoMatched = "AutoMatched";
    public const string Ambiguous = "Ambiguous";
    public const string UserConfirmed = "UserConfirmed";
    public const string NoSet = "NoSet";
}

public sealed record RomCopyMetadata(
    long GameCopyId,
    long? ScanFolderId,
    long? EmulatorProfileId,
    string SystemKey,
    int RaConsoleId,
    string RomPathNormalized,
    string ArchiveEntryName,
    long FileSizeBytes,
    DateTimeOffset? FileModifiedUtc,
    string DiscGroupKey,
    int? DiscNumber,
    string? RomHash,
    string? RomHashAlgorithm,
    string RomHashState,
    string RaMatchState,
    string? RaGameId,
    string? RaMatchedTitle,
    DateTimeOffset? LastVerifiedAtUtc);

public sealed record RetroAchievementsHashEntry(
    int RaConsoleId,
    string Hash,
    string RaGameId,
    string Title,
    string? ImageIconUrl,
    string? BoxArtUrl,
    int NumAchievements,
    int Points,
    DateTimeOffset CachedAtUtc);

public sealed record RetroAchievementsCatalogGame(
    int RaConsoleId,
    string RaGameId,
    string Title,
    string? ImageIconUrl,
    string? BoxArtUrl,
    int NumAchievements,
    int Points);

public sealed record RomHashResult(
    string? Hash,
    string Algorithm,
    string State,
    string? ArchiveEntryName = null,
    string? Diagnostic = null);

public enum RomScanChangeKind
{
    New = 0,
    Moved = 1,
    Duplicate = 2,
    Updated = 3,
    Unchanged = 4,
    Retired = 5
}

public sealed record RomSkippedFile(
    string FilePath,
    string ReasonCode,
    string ReasonText);

public sealed record RomScanCandidate(
    string RomPath,
    string RomPathNormalized,
    string CleanTitle,
    string OriginalFileName,
    string SystemKey,
    int RaConsoleId,
    string PlatformDisplayName,
    long FileSizeBytes,
    DateTimeOffset? FileModifiedUtc,
    string DiscGroupKey,
    int? DiscNumber,
    string? ArchiveEntryName,
    string? RomHash,
    string? RomHashAlgorithm,
    string RomHashState,
    string RaMatchState,
    string? RaGameId,
    string? RaMatchedTitle,
    string? RaCoverUrl,
    int RaAchievementCount,
    bool IsAlreadyInLibrary,
    bool IsRetired,
    string? Diagnostic = null,
    RomScanChangeKind ChangeKind = RomScanChangeKind.New)
{
    public string DisplayTitle => !string.IsNullOrWhiteSpace(RaMatchedTitle) ? RaMatchedTitle : CleanTitle;
}

public sealed record RomScanPreview(
    RomScanFolder Folder,
    EmulatorProfile? Emulator,
    IReadOnlyList<RomScanCandidate> Candidates,
    int SkippedTrackFiles,
    int MissingExistingCopies,
    bool UsedCachedRaIndex,
    string? RaIndexNotice = null,
    IReadOnlyList<RomSkippedFile>? SkippedFiles = null)
{
    public IReadOnlyList<RomSkippedFile> SkippedFileDetails => SkippedFiles ?? Array.Empty<RomSkippedFile>();
    public int ReadyCount => Candidates.Count(item => !item.IsRetired);
    public int RaMatchedCount => Candidates.Count(item => item.RaMatchState == RomRaMatchStates.AutoMatched);
    public int NoSetCount => Candidates.Count(item => item.RaMatchState == RomRaMatchStates.NoSet);
    public int UnmatchedCount => Candidates.Count(item => item.RaMatchState is RomRaMatchStates.Unmatched or RomRaMatchStates.Ambiguous);
    public int NewCount => Candidates.Count(item => !item.IsAlreadyInLibrary && !item.IsRetired && item.ChangeKind == RomScanChangeKind.New);
    public int MovedCount => Candidates.Count(item => item.ChangeKind == RomScanChangeKind.Moved);
    public int DuplicateCount => Candidates.Count(item => item.ChangeKind == RomScanChangeKind.Duplicate);
    public int UpdatedCount => Candidates.Count(item => item.ChangeKind == RomScanChangeKind.Updated);
    public int UnchangedCount => Candidates.Count(item => item.ChangeKind == RomScanChangeKind.Unchanged);
}

public sealed record RomImportReport(
    int Added,
    int Updated,
    int Relocated,
    int MarkedMissing,
    int SkippedRetired,
    int RaLinked,
    int TotalProcessed,
    int Unchanged = 0);
