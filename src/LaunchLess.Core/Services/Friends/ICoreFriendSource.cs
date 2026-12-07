using System.Text.Json;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Read-only cross-platform friend source contract. Implementations never send messages or mutate remote friend lists.
/// </summary>
public interface ICoreFriendSource
{
    string Provider { get; }

    /// <summary>True when the platform has no public documented friends API.</summary>
    bool Experimental { get; }

    /// <summary>Reads the full friend list or only live presence states for already-known accounts.</summary>
    Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default);
}

/// <summary>
/// Short-lived GOG web access token and account identity shared between GOG friends and GOG achievements.
/// </summary>
public sealed record CoreGogWebAccess(string UserId, string AccessToken, DateTimeOffset ExpiresAtUtc)
{
    public static CoreGogWebAccess? ParseWebAccess(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("isLoggedIn", out var logged)
            || logged.ValueKind != JsonValueKind.True)
        {
            return null;
        }

        var id = ReadId(root, "userId");
        var token = ReadText(root, "accessToken");
        if (!IsValidUserId(id) || token.Length is 0 or > 4096)
            return null;

        var seconds = root.TryGetProperty("accessTokenExpires", out var expires)
            && expires.TryGetInt64(out var value)
            && value > 0
            ? value
            : 600;
        return new CoreGogWebAccess(id, token, DateTimeOffset.UtcNow.AddSeconds(Math.Min(seconds, 3600)));
    }

    internal static bool IsValidUserId(string value) =>
        value.Length is > 0 and <= 24 && value.All(char.IsAsciiDigit);

    internal static string ReadText(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    internal static string ReadId(JsonElement root, string property) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(property, out var value)
            ? value.ValueKind == JsonValueKind.Number
                ? value.GetRawText()
                : value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty
            : string.Empty;
}

/// <summary>
/// Canonical provider IDs, display names, and deep-link URI helpers for the cross-platform friends engine.
/// </summary>
public static class CoreFriendProviders
{
    public const string Steam = "Steam";
    public const string Epic = "Epic";
    public const string Gog = "GOG";
    public const string EA = "EA";
    public const string Ubisoft = "Ubisoft";
    public const string Rockstar = "Rockstar";
    public const string Xbox = "Xbox";
    public const string PlayStation = "PlayStation";

    public static IReadOnlyList<string> All { get; } = [Steam, Epic, Gog, EA, Ubisoft, Rockstar, Xbox, PlayStation];

    public static string DisplayName(string provider) => provider switch
    {
        Epic => "Epic Games",
        Ubisoft => "Ubisoft Connect",
        Rockstar => "Rockstar Games",
        PlayStation => "PlayStation Network",
        _ => provider
    };

    public static bool IsExperimental(string provider) =>
        provider is Epic or Gog or EA or Ubisoft or Rockstar or PlayStation or Xbox;

    public static Uri? ChatUri(string provider, string externalId) => provider switch
    {
        Steam when externalId.Length == 17 && externalId.All(char.IsAsciiDigit) => new Uri("steam://friends/message/" + externalId),
        _ => null
    };

    public static Uri? ProfileUri(string provider, string externalId, string displayName, string? profileUrl)
    {
        if (Uri.TryCreate(profileUrl, UriKind.Absolute, out var given) && given.Scheme == Uri.UriSchemeHttps)
            return given;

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
