using LauncherLess.Desktop.Models.Epic;
using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services.Epic;

namespace LauncherLess.Desktop.Services.Friends;

// Epic friends with the session of the connected Epic account. Experimental: the services are the launcher's own. When the
// states cannot be read the list is still shown, with the states unknown.
public sealed class EpicFriendSource(EpicApiClient api, EpicSessionManager sessions) : IFriendSource
{
    public string Provider => FriendProviders.Epic;
    public bool Experimental => true;

    public async Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        EpicSession session;
        try
        {
            if (await sessions.GetCurrentWithoutRenewalAsync(ct) is null) return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);
            session = await sessions.GetValidAsync(ct: ct);
        }
        catch (EpicApiException error) when (error.Failure == EpicFailure.Authentication)
        { return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateEpicReconnect")); }
        catch (EpicApiException) { return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable")); }

        try { return await ReadWithAsync(session, mode, known, ct); }
        catch (EpicApiException error) when (error.Failure == EpicFailure.Authentication)
        {
            try
            {
                session = await sessions.GetValidAsync(forceRenewal: true, ct, session.AccessToken);
                return await ReadWithAsync(session, mode, known, ct);
            }
            catch (EpicApiException retry) { return Failure(retry); }
        }
        catch (EpicApiException error) { return Failure(error); }
    }

    private async Task<FriendSourceResult> ReadWithAsync(EpicSession session, FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        var listIncluded = mode == FriendReadMode.Full || known.Count == 0;
        var friendsTask = listIncluded ? ReadFriendIdentitiesAsync(session, ct) : Task.FromResult<List<FriendIdentity>>([]);
        var lastOnlineTask = ReadLastOnlineAsync(session, ct);
        var presenceTask = ReadPresenceStatesAsync(session, ct);
        await Task.WhenAll(friendsTask, lastOnlineTask, presenceTask);

        var friends = await friendsTask;
        var lastOnline = await lastOnlineTask;
        var (states, statesRead) = await presenceTask;
        var ids = listIncluded ? friends.Select(friend => friend.ExternalId).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : known.Select(account => account.ExternalId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var presence = new List<FriendPresence>(ids.Count);
        foreach (var id in ids)
        {
            lastOnline.TryGetValue(id, out var seen);
            DateTimeOffset? seenAt = seen == default ? null : seen;
            if (states.TryGetValue(id, out var state)) presence.Add(ToPresence(state, seenAt) with { ExternalId = id });
            // a friend missing from the states that were read is not connected
            else presence.Add(new FriendPresence(Provider, id, statesRead ? FriendAvailability.Offline : FriendAvailability.Unknown, LastOnlineUtc: seenAt));
        }
        return new FriendSourceResult(Provider, session.AccountId, FriendListState.Complete, friends, presence, listIncluded);
    }

    private async Task<List<FriendIdentity>> ReadFriendIdentitiesAsync(EpicSession session, CancellationToken ct)
    {
        var entries = await api.GetFriendsAsync(session, ct);
        var names = await api.GetAccountNamesAsync(session, entries.Select(entry => entry.AccountId).ToArray(), ct);
        var friends = new List<FriendIdentity>(entries.Count);
        foreach (var entry in entries)
        {
            names.TryGetValue(entry.AccountId, out var account);
            var name = !string.IsNullOrWhiteSpace(account.Name) ? account.Name
                : !string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.DisplayName : entry.AccountId[..8];
            friends.Add(new FriendIdentity(Provider, entry.AccountId, name, account.Avatar, null, entry.FriendSinceUtc));
        }
        return friends;
    }

    private async Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadLastOnlineAsync(EpicSession session, CancellationToken ct)
    {
        try { return await api.GetFriendLastOnlineAsync(session, ct); }
        catch (EpicApiException) { return new Dictionary<string, DateTimeOffset>(); } // Last-online history is optional when presence is available.
    }

    private async Task<(Dictionary<string, EpicFriendPresence> States, bool StatesRead)> ReadPresenceStatesAsync(EpicSession session, CancellationToken ct)
    {
        var states = new Dictionary<string, EpicFriendPresence>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var state in await api.GetFriendPresenceAsync(session, ct)) states[state.AccountId] = state;
            return (states, true);
        }
        catch (EpicApiException error) when (error.Failure is not EpicFailure.Authentication)
        {
            return (states, false);
        }
    }

    internal static FriendPresence ToPresence(EpicFriendPresence state, DateTimeOffset? lastOnline)
    {
        var status = state.Status.Trim().ToLowerInvariant();
        var availability = status switch
        {
            "" => FriendAvailability.Unknown,
            "offline" or "unavailable" => FriendAvailability.Offline,
            _ when status.Contains("away") || status is "xa" => FriendAvailability.Away,
            _ when status.Contains("dnd") || status.Contains("busy") || status.Contains("disturb") => FriendAvailability.Busy,
            _ => FriendAvailability.Online
        };
        if (availability >= FriendAvailability.Away && state.IsPlaying)
            availability = FriendAvailability.Playing;
        return new FriendPresence(FriendProviders.Epic, state.AccountId, availability, state.GameTitle, state.GameId,
            availability == FriendAvailability.Playing ? state.Activity : null,
            availability >= FriendAvailability.Away ? DateTimeOffset.UtcNow : lastOnline);
    }

    private FriendSourceResult Failure(EpicApiException error) => error.Failure switch
    {
        EpicFailure.Authentication => FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateEpicReconnect")),
        EpicFailure.Permission => FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission")),
        _ => FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"))
    };
}
