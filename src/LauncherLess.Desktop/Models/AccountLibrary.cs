namespace LauncherLess.Desktop.Models;

public sealed record AccountLibraryGame(string Id, string Title, string LaunchUri, long? PlaytimeSeconds = null,
    DateTimeOffset? LastPlayedAtUtc = null, string? CoverUrl = null, string? InstallDirectory = null);
public sealed record AccountLibrarySnapshot(string Provider, string AccountId, string DisplayName, IReadOnlyList<AccountLibraryGame> Games);
public sealed record AccountLibraryReport(int Added, int Linked, int Updated, int Total);
