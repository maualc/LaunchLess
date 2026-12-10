using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Desktop.Services.Friends;

/// <summary>A platform whose friends LaunchLess can show. Reads only: nothing is ever sent to a friend or changed on the platform.</summary>
public interface IFriendSource
{
    string Provider { get; }

    /// <summary>True when the platform has no public interface for friends and the one used may change without notice.</summary>
    bool Experimental { get; }

    /// <summary>Reads the list (<see cref="FriendReadMode.Full"/>) or only the states of the friends already known.</summary>
    Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct);
}

/// <summary>The marks and names of the platforms that can have friends, in the order they are shown.</summary>
public static class FriendProviders
{
    public const string Steam = "Steam", Epic = "Epic", Gog = "GOG", EA = "EA", Ubisoft = "Ubisoft", Rockstar = "Rockstar", Xbox = "Xbox", PlayStation = "PlayStation";
    public static IReadOnlyList<string> All { get; } = [Steam, Epic, Gog, EA, Ubisoft, Rockstar, Xbox, PlayStation];

    public static string DisplayName(string provider) => provider switch
    {
        Epic => "Epic Games",
        Ubisoft => "Ubisoft Connect",
        Rockstar => "Rockstar Games",
        PlayStation => "PlayStation Network",
        _ => provider
    };

    public static bool IsExperimental(string provider) => provider is Epic or Gog or EA or Ubisoft or Rockstar or PlayStation or Xbox;

    /// <summary>An address that opens a chat with the friend in the platform's own client, where it has one.</summary>
    public static Uri? ChatUri(string provider, string externalId) => provider switch
    {
        Steam when externalId.Length == 17 && externalId.All(char.IsAsciiDigit) => new Uri("steam://friends/message/" + externalId),
        _ => null
    };

    /// <summary>The friend's public profile on the web, when the platform did not give one.</summary>
    public static Uri? ProfileUri(string provider, string externalId, string displayName, string? profileUrl)
    {
        if (Uri.TryCreate(profileUrl, UriKind.Absolute, out var given) && given.Scheme == Uri.UriSchemeHttps) return given;
        return provider switch
        {
            Steam when externalId.Length == 17 && externalId.All(char.IsAsciiDigit) => new Uri("https://steamcommunity.com/profiles/" + externalId),
            Xbox when !string.IsNullOrWhiteSpace(displayName) => new Uri("https://www.xbox.com/play/user/" + Uri.EscapeDataString(displayName)),
            PlayStation when !string.IsNullOrWhiteSpace(displayName) => new Uri("https://profile.playstation.com/" + Uri.EscapeDataString(displayName)),
            Gog when !string.IsNullOrWhiteSpace(displayName) => new Uri("https://www.gog.com/u/" + Uri.EscapeDataString(displayName)),
            _ => null
        };
    }
}
