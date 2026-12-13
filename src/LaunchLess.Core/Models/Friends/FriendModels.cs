namespace LaunchLess.Desktop.Models.Friends;

/// <summary>What a friend is doing, from least to most present. A friend with several accounts shows the highest one.</summary>
public enum FriendAvailability { Unknown = 0, Offline = 1, Away = 2, Busy = 3, Online = 4, Playing = 5 }

/// <summary>How a platform answered the last time its friends were read. A failure never stands for an empty list.</summary>
public enum FriendListState { Pending, Complete, PrivateList, NoPermission, NeedsReconnect, NotConnected, Unavailable, Disabled }

/// <summary>A friend as a platform lists it.</summary>
public sealed record FriendIdentity(
    string Provider,
    string ExternalId,
    string DisplayName,
    string? AvatarUrl = null,
    string? ProfileUrl = null,
    DateTimeOffset? FriendSinceUtc = null);

/// <summary>A friend's state on one platform at the time it was read. Kept in memory only.</summary>
public sealed record FriendPresence(
    string Provider,
    string ExternalId,
    FriendAvailability Availability,
    string? GameTitle = null,
    string? GameId = null,
    string? Detail = null,
    DateTimeOffset? LastOnlineUtc = null,
    string? Platform = null);

/// <summary>
/// One read of a platform. <see cref="ListIncluded"/> is false when only the states were read: the stored list is then kept
/// as it is and only the names and pictures of the friends already known are brought up to date.
/// </summary>
public sealed record FriendSourceResult(
    string Provider,
    string? OwnerAccountId,
    FriendListState State,
    IReadOnlyList<FriendIdentity> Friends,
    IReadOnlyList<FriendPresence> Presence,
    bool ListIncluded,
    string? Message = null)
{
    public static FriendSourceResult Failed(string provider, FriendListState state, string? message = null) =>
        new(provider, null, state, [], [], false, message);
}

public enum FriendReadMode { Full, Presence }

/// <summary>A platform account of a friend as kept in the library.</summary>
public sealed record StoredFriendAccount(
    long Id,
    long PersonId,
    string Provider,
    string OwnerAccountId,
    string ExternalId,
    string DisplayName,
    string? AvatarUrl,
    string? AvatarPath,
    string? ProfileUrl,
    DateTimeOffset? FriendSinceUtc,
    DateTimeOffset? LastOnlineUtc);

/// <summary>A person of the unified list: one or more platform accounts, the nickname given here, whether it is a favourite, and an optional custom avatar path.</summary>
public sealed record StoredFriendPerson(long Id, string? Nickname, bool IsFavorite, IReadOnlyList<StoredFriendAccount> Accounts, bool IsHidden = false, string? CustomAvatarPath = null);

/// <summary>A game copy of the library that a friend's game can point to.</summary>
public sealed record FriendGameLink(long GameId, string Store, string ExternalId, string? ProviderNamespace, string Title);
