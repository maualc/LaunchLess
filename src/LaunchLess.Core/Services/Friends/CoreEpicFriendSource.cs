using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services.Epic;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Cross-platform Epic Games friend source backed by <see cref="EpicApiClient"/> and <see cref="EpicSessionManager"/>.
/// </summary>
public sealed class CoreEpicFriendSource(EpicApiClient api, EpicSessionManager sessions) : ICoreFriendSource
{
    public string Provider => CoreFriendProviders.Epic;
    public bool Experimental => true;

    public async Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default)
    {
        EpicSession session;
        try
        {
            if (await sessions.GetCurrentWithoutRenewalAsync(ct).ConfigureAwait(false) is null)
                return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);
            session = await sessions.GetValidAsync(ct: ct).ConfigureAwait(false);
        }
        catch (EpicApiException ex) when (ex.Failure == EpicFailure.Authentication)
        {
            return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateEpicReconnect"));
        }
        catch (EpicApiException)
        {
            return FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"));
        }

        try
        {
            return await ReadWithAsync(session, mode, known, ct).ConfigureAwait(false);
        }
        catch (EpicApiException ex) when (ex.Failure == EpicFailure.Authentication)
        {
            try
            {
                session = await sessions.GetValidAsync(forceRenewal: true, ct: ct, rejectedAccessToken: session.AccessToken).ConfigureAwait(false);
                return await ReadWithAsync(session, mode, known, ct).ConfigureAwait(false);
            }
            catch (EpicApiException retry)
            {
                return Failure(retry);
            }
        }
        catch (EpicApiException ex)
        {
            return Failure(ex);
        }
    }

    private async Task<FriendSourceResult> ReadWithAsync(
        EpicSession session,
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct)
    {
        var listIncluded = mode == FriendReadMode.Full || known.Count == 0;
        var friendsTask = listIncluded ? ReadFriendIdentitiesAsync(session, ct) : Task.FromResult<List<FriendIdentity>>([]);
        var lastOnlineTask = ReadLastOnlineAsync(session, ct);
        var presenceTask = ReadPresenceStatesAsync(session, ct);
        await Task.WhenAll(friendsTask, lastOnlineTask, presenceTask).ConfigureAwait(false);

        var friends = await friendsTask.ConfigureAwait(false);
        var lastOnline = await lastOnlineTask.ConfigureAwait(false);
        var (states, statesRead) = await presenceTask.ConfigureAwait(false);

        var ids = listIncluded
            ? friends.Select(f => f.ExternalId).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : known.Select(a => a.ExternalId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var presence = new List<FriendPresence>(ids.Count);
        foreach (var id in ids)
        {
            lastOnline.TryGetValue(id, out var seen);
            DateTimeOffset? seenAt = seen == default ? null : seen;
            if (states.TryGetValue(id, out var state))
                presence.Add(ToPresence(state, seenAt) with { ExternalId = id });
            else
                presence.Add(new FriendPresence(Provider, id, statesRead ? FriendAvailability.Offline : FriendAvailability.Unknown, LastOnlineUtc: seenAt));
        }

        return new FriendSourceResult(Provider, session.AccountId, FriendListState.Complete, friends, presence, listIncluded);
    }

    private async Task<List<FriendIdentity>> ReadFriendIdentitiesAsync(EpicSession session, CancellationToken ct)
    {
        var entries = await api.GetFriendsAsync(session, ct).ConfigureAwait(false);
        var names = await api.GetAccountNamesAsync(session, entries.Select(e => e.AccountId).ToArray(), ct).ConfigureAwait(false);
        var friends = new List<FriendIdentity>(entries.Count);
        foreach (var entry in entries)
        {
            names.TryGetValue(entry.AccountId, out var account);
            var name = !string.IsNullOrWhiteSpace(account.Name)
                ? account.Name
                : !string.IsNullOrWhiteSpace(entry.DisplayName)
                    ? entry.DisplayName
                    : entry.AccountId.Length >= 8 ? entry.AccountId[..8] : entry.AccountId;
            friends.Add(new FriendIdentity(Provider, entry.AccountId, name, account.Avatar, null, entry.FriendSinceUtc));
        }
        return friends;
    }

    private async Task<IReadOnlyDictionary<string, DateTimeOffset>> ReadLastOnlineAsync(EpicSession session, CancellationToken ct)
    {
        try { return await api.GetFriendLastOnlineAsync(session, ct).ConfigureAwait(false); }
        catch (EpicApiException) { return new Dictionary<string, DateTimeOffset>(); }
    }

    private async Task<(Dictionary<string, EpicFriendPresence> States, bool StatesRead)> ReadPresenceStatesAsync(EpicSession session, CancellationToken ct)
    {
        var states = new Dictionary<string, EpicFriendPresence>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var state in await api.GetFriendPresenceAsync(session, ct).ConfigureAwait(false))
                states[state.AccountId] = state;
            return (states, true);
        }
        catch (EpicApiException ex) when (ex.Failure is not EpicFailure.Authentication)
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

        return new FriendPresence(
            CoreFriendProviders.Epic,
            state.AccountId,
            availability,
            state.GameTitle,
            state.GameId,
            availability == FriendAvailability.Playing ? state.Activity : null,
            availability >= FriendAvailability.Away ? DateTimeOffset.UtcNow : lastOnline);
    }

    private FriendSourceResult Failure(EpicApiException ex) => ex.Failure switch
    {
        EpicFailure.Authentication => FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, LocalizationService.TranslateKey("FriendsStateEpicReconnect")),
        EpicFailure.Permission => FriendSourceResult.Failed(Provider, FriendListState.NoPermission, LocalizationService.TranslateKey("FriendsStateNoPermission")),
        _ => FriendSourceResult.Failed(Provider, FriendListState.Unavailable, LocalizationService.TranslateKey("FriendsStateUnavailable"))
    };
}
