using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Friends;
using System.Net.Http;

namespace LauncherLess.Desktop.ViewModels;

// The friends of the connected platforms, shared by the desktop panel and Console.
public sealed partial class MainViewModel
{
    private static readonly HttpClient FriendsHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    public FriendsService Friends { get; private set; } = null!;

    /// <summary>Creates the friends list with the platforms the library can read without a window; the others are added later.</summary>
    public void InitializeFriends(SteamWebApiClient steamApi)
    {
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabaseLocation))!, "Media", "Friends");
        Friends = new FriendsService(_store,
        [
            new SteamFriendSource(steamApi, _steamWebSessions, _steamCredentials, () => RenewSteamSessionAsync),
            new EpicFriendSource(EpicApi, _epicSessions)
        ], new FriendAvatarCache(folder, FriendsHttp));
    }
}
