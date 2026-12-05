using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

internal sealed record LibraryEntry(string Key, string Title, string Source, GameCopy? LocalCopy,
    string? SteamAppId, SteamDistribution? SteamDistribution, long? GameId = null, string? SteamMediaId = null)
{
    public bool CanPlay => SteamDistribution.HasValue || LocalCopy is not null;
}
