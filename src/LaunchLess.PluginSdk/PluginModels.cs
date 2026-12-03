namespace LaunchLess.PluginSdk;

public sealed record PluginGameCopyInfo(
    long CopyId,
    string Store,
    string ExternalId,
    string LaunchTarget,
    string WorkingDirectory,
    bool IsInstalled,
    long PlaytimeSeconds);

public sealed record PluginGameInfo(
    long GameId,
    string Title,
    string Platform,
    string ExecutablePath,
    string WorkingDirectory,
    string Tags,
    bool IsFavorite,
    bool IsInstalled,
    long PlaytimeSeconds,
    DateTimeOffset? LastPlayedAtUtc,
    IReadOnlyList<PluginGameCopyInfo> Copies);

public sealed record PluginGameEvent(
    string LaunchId,
    long GameId,
    long GameCopyId,
    string GameTitle,
    string? Store,
    string? ExecutablePath,
    int? ProcessId,
    DateTimeOffset OccurredAtUtc);

public sealed record PluginSessionCompletedEvent(
    string LaunchId,
    long GameId,
    string GameTitle,
    long DurationSeconds,
    long? TotalPlaytimeSeconds,
    bool Persisted,
    DateTimeOffset CompletedAtUtc);

public sealed record PluginGameAction(
    string ActionId,
    string Label,
    string? Description = null,
    bool ConfirmBeforeRun = false);

public sealed record PluginActionResult(
    bool Succeeded,
    string? Message = null,
    string? OpenUrl = null);

public enum PluginNotificationSeverity
{
    Notice,
    Warning
}

public sealed record PluginNotificationRequest(
    string Key,
    string Title,
    string? Message = null,
    PluginNotificationSeverity Severity = PluginNotificationSeverity.Notice);

public sealed record PluginMetadataQuery(
    string Title,
    string? Platform = null,
    int? Year = null);

public sealed record PluginMetadataCandidate(
    string ExternalId,
    string Title,
    IReadOnlyList<string> Platforms,
    DateTimeOffset? ReleaseDate,
    IReadOnlyDictionary<string, string?> Fields,
    IReadOnlyDictionary<string, string?> Images,
    string? Edition = null);

public sealed record PluginOffersRequest(
    string CountryCode,
    string? ContinuationCursor = null);

public sealed record PluginOfferItem(
    string ExternalId,
    string Title,
    string StoreName,
    string OfferUrl,
    decimal? Price,
    decimal? RegularPrice,
    string? CurrencyCode,
    int? DiscountPercent,
    bool IsFree,
    string? ImageUrl = null,
    string? Description = null,
    DateTimeOffset? EndsAtUtc = null);

public sealed record PluginOfferBatch(
    bool Succeeded,
    IReadOnlyList<PluginOfferItem> Offers,
    string? ErrorMessage = null,
    string? NextCursor = null);

public sealed record PluginAchievementContext(
    string ExternalTitleId,
    string GameTitle,
    string? PlatformVariant = null,
    string Mode = "Default");

public sealed record PluginAchievementItem(
    string ExternalId,
    string Name,
    string Description,
    string? IconUrl = null,
    string? LockedIconUrl = null,
    bool IsSecret = false,
    double? RarityPercent = null);

public sealed record PluginAchievementCatalog(
    IReadOnlyList<PluginAchievementItem> Items,
    bool IsComplete = true);

public sealed record PluginAchievementUnlock(
    string ExternalId,
    bool IsUnlocked,
    DateTimeOffset? UnlockedAtUtc = null);

public sealed record PluginAchievementProgress(
    IReadOnlyList<PluginAchievementUnlock> Unlocks,
    bool IsComplete = true);

public sealed record PluginFriendEntry(
    string ExternalId,
    string DisplayName,
    string Status,
    string? CurrentGame = null,
    string? AvatarUrl = null,
    string? ProfileUrl = null);

public sealed record PluginFriendResult(
    bool Succeeded,
    IReadOnlyList<PluginFriendEntry> Friends,
    string? ErrorMessage = null);

public sealed record PluginLibraryGame(
    string ExternalId,
    string Title,
    string LaunchTarget,
    string Arguments = "",
    string WorkingDirectory = "",
    bool IsInstalled = false,
    bool IsOwned = false,
    long? PlaytimeSeconds = null,
    DateTimeOffset? LastPlayedAtUtc = null,
    string? CoverUrl = null,
    string? BackgroundUrl = null,
    string? IconUrl = null);

public sealed record PluginLibrarySnapshot(
    bool Succeeded,
    string AccountId,
    string AccountDisplayName,
    IReadOnlyList<PluginLibraryGame> Games,
    bool IsComplete = true,
    string? ErrorMessage = null);

public sealed record PluginEmulatorSystem(
    string Key,
    string DisplayName,
    string ShortName,
    string? Family = null,
    string? Requirement = null,
    string? GuideMarkdown = null)
{
    // Backward-compatible v1.0 constructor signature.
    public PluginEmulatorSystem(string key, string displayName, string shortName)
        : this(key, displayName, shortName, null, null, null) { }
}

public sealed record PluginEmulatorEntry(
    string Name,
    string DownloadUrl,
    IReadOnlyList<string> SystemKeys,
    string Kind = "Standalone",
    string? AccentColorHex = null,
    string? LogoUrl = null,
    string? ConsoleLogoRelativePath = null,
    string? Instructions = null,
    string? Requirement = null,
    string? DocumentationUrl = null,
    string? CompatibilityUrl = null,
    IReadOnlyList<string>? Formats = null)
{
    // Backward-compatible v1.0 constructor signature.
    public PluginEmulatorEntry(
        string name,
        string downloadUrl,
        IReadOnlyList<string> systemKeys,
        string kind,
        string? accentColorHex,
        string? logoUrl,
        string? consoleLogoRelativePath)
        : this(name, downloadUrl, systemKeys, kind, accentColorHex, logoUrl, consoleLogoRelativePath, null, null, null, null, null) { }
}

public sealed record PluginEmulatorCatalog(
    string? SectionTitle,
    IReadOnlyList<PluginEmulatorSystem> Systems,
    IReadOnlyList<PluginEmulatorEntry> Emulators);

public sealed record PluginRomSourceOption(
    string Key,
    string Label);

public sealed record PluginRomCatalogInfo(
    string Title,
    string? Description,
    IReadOnlyList<PluginEmulatorSystem> Systems,
    string? SourceLabel = null,
    IReadOnlyList<PluginRomSourceOption>? Sources = null,
    IReadOnlyList<string>? QuickSuggestions = null)
{
    // Backward-compatible v1.0 constructor signature.
    public PluginRomCatalogInfo(
        string title,
        string? description,
        IReadOnlyList<PluginEmulatorSystem> systems,
        string? sourceLabel)
        : this(title, description, systems, sourceLabel, null, null) { }
}

public sealed record PluginRomSearchQuery(
    string Query,
    string? SystemKey = null,
    int Page = 1,
    string? SourceKey = null)
{
    // Backward-compatible v1.0 constructor signature.
    public PluginRomSearchQuery(string query, string? systemKey, int page)
        : this(query, systemKey, page, null) { }
}

public sealed record PluginRomEntry(
    string Id,
    string Title,
    string SystemKey,
    string SystemName,
    string FileName,
    string? Developer = null,
    string? License = null,
    string? Details = null,
    string? ScreenshotUrl = null,
    string? SourceUrl = null,
    string? DownloadToken = null,
    string? SourceName = null,
    string? Format = null,
    string? Region = null,
    string? SizeLabel = null,
    string? Description = null,
    bool CanDownload = true)
{
    // Backward-compatible v1.0 constructor signature.
    public PluginRomEntry(
        string id,
        string title,
        string systemKey,
        string systemName,
        string fileName,
        string? developer,
        string? license,
        string? details,
        string? screenshotUrl,
        string? sourceUrl,
        string? downloadToken)
        : this(id, title, systemKey, systemName, fileName, developer, license, details, screenshotUrl, sourceUrl, downloadToken, null, null, null, null, null, true) { }
}

public sealed record PluginRomSearchPage(
    bool Succeeded,
    IReadOnlyList<PluginRomEntry> Items,
    int CurrentPage,
    int TotalPages,
    string? ErrorMessage = null);

public sealed record PluginRomDownloadRequest(
    string Id,
    string FileName,
    string? DownloadToken = null);

public sealed record PluginRomDownloadResult(
    bool Succeeded,
    string? StagedRelativePath = null,
    string? ErrorMessage = null);
