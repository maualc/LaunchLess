using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record LibraryEntry(string Key, string Title, string Source, GameCopy? LocalCopy,
    string? SteamAppId, SteamDistribution? SteamDistribution, long? GameId = null, string? SteamMediaId = null,
    GameCopy? DownloadCopy = null, LinuxManagedInstallation? ManagedInstallation = null)
{
    public bool CanPlay => SteamDistribution.HasValue || LocalCopy is not null;
    public Game? Game { get; init; }
    public IEnumerable<string> StoreIds => Game?.LibraryStoreIds ?? [Source];
    public string PlaytimeLabel => Game?.LibraryPlaytimeLabel ?? Game.NoPlaytimeLabel;
}
