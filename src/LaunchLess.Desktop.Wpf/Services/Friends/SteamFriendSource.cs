using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services.Authentication;
using System.Net.Http;
using System.Security.Cryptography;

namespace LaunchLess.Desktop.Services.Friends;

// Steam friends through the connected account: the web session when there is one (it also reads a private list), the Web API
// key otherwise. An expired web session is renewed once from the saved browser profile.
public sealed class SteamFriendSource(
    SteamWebApiClient api,
    SteamWebSessionStore sessions,
    SteamCredentialStore credentials,
    Func<Func<SteamWebSessionCandidate, CancellationToken, Task<SteamWebSessionValidation>>?> renew) : IFriendSource
{
    public string Provider => FriendProviders.Steam;
    public bool Experimental => false;

    public async Task<FriendSourceResult> ReadAsync(FriendReadMode mode, IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        var method = await sessions.GetActiveMethodAsync(ct);
        SteamWebSessionCandidate? session = null;
        if (method != "api")
        {
            try { session = await sessions.GetAsync(ct); }
            catch (CryptographicException) { }
        }
        if (session is null && method == "web")
            return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, Text("FriendsStateSteamReconnect"));

        string? apiKey = null;
        string? steamId = session?.AccountId;
        if (session is null)
        {
            try { apiKey = await credentials.GetApiKeyAsync(ct); }
            catch (Exception error) when (error is CryptographicException or FormatException) { }
            steamId = await credentials.GetSteamIdAsync(ct);
        }
        if (string.IsNullOrWhiteSpace(steamId) || session is null && string.IsNullOrWhiteSpace(apiKey))
            return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);

        known = known.Where(account => account.OwnerAccountId == steamId).ToArray();
        try { return await ReadWithAsync(session?.AuthorizationToken, apiKey, steamId, mode, known, ct); }
        catch (ProviderConnectionRequiredException) when (session is not null && renew() is { } renewSession)
        {
            // the web access lasts about a day: renew it from the saved sign-in and try once more
            SteamWebSessionValidation validation;
            try { validation = await renewSession(session, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (ProviderConnectionRequiredException error) { return Failure(error); }
            catch (Exception) { return Unavailable(); }
            if (validation.Candidate.AccountId != session.AccountId || validation.Candidate.ProfileId != session.ProfileId)
                return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, Text("FriendsStateSteamReconnect"));
            var current = await sessions.GetAsync(ct);
            if (current?.AccountId != session.AccountId || current.ProfileId != session.ProfileId
                || await sessions.GetActiveMethodAsync(ct) == "api")
                return Unavailable();

            var refreshed = current;
            if (current.AuthorizationToken == session.AuthorizationToken)
            {
                await sessions.SaveAsync(validation, ct);
                refreshed = validation.Candidate;
            }
            try { return await ReadWithAsync(refreshed.AuthorizationToken, null, steamId, mode, known, ct); }
            catch (ProviderConnectionRequiredException) { return Unavailable(); }
            catch (Exception retryError) when (retryError is not OperationCanceledException) { return Failure(retryError); }
        }
        catch (Exception error) when (error is not OperationCanceledException) { return Failure(error); }
    }

    /// <summary>A friend's unlocked achievements in a Steam game, read with the connected account; null when hidden or not available.</summary>
    public async Task<(int Unlocked, int Total)?> GetFriendAchievementsAsync(string friendSteamId, uint appId, CancellationToken ct)
    {
        SteamWebSessionCandidate? session = null;
        try { session = await sessions.GetAsync(ct); }
        catch (CryptographicException) { }
        string? apiKey = null;
        if (session is null)
        {
            try { apiKey = await credentials.GetApiKeyAsync(ct); }
            catch (CryptographicException) { }
        }
        if (session is null && string.IsNullOrWhiteSpace(apiKey)) return null;
        try { return await api.GetPlayerAchievementCountAsync(session?.AuthorizationToken, apiKey, friendSteamId, appId, ct); }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException) { return null; }
    }

    internal async Task<IReadOnlyDictionary<uint, string>?> GetComparisonLibraryAsync(string? friendSteamId, CancellationToken ct)
    {
        SteamWebSessionCandidate? session = null;
        if (await sessions.GetActiveMethodAsync(ct) != "api")
        {
            try { session = await sessions.GetAsync(ct); }
            catch (CryptographicException) { }
        }

        var ownLibrary = friendSteamId is null;
        if (session is not null)
        {
            try
            {
                return await api.GetComparisonLibraryAsync(session.AuthorizationToken, null, friendSteamId ?? session.AccountId, ownLibrary, ct);
            }
            catch (ProviderConnectionRequiredException)
            {
                // A saved API key can also read this library when it belongs to the active account.
            }
        }

        string? apiKey = null;
        try { apiKey = await credentials.GetApiKeyAsync(ct); }
        catch (Exception error) when (error is CryptographicException or FormatException) { }
        var owner = await credentials.GetSteamIdAsync(ct);
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(apiKey) || session is not null && owner != session.AccountId)
            throw new ProviderConnectionRequiredException(Text("FriendsCompareLibraryReconnect"));
        return await api.GetComparisonLibraryAsync(null, apiKey, friendSteamId ?? owner, ownLibrary, ct);
    }

    private async Task<FriendSourceResult> ReadWithAsync(string? token, string? apiKey, string steamId, FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known, CancellationToken ct)
    {
        var listIncluded = mode == FriendReadMode.Full || known.Count == 0;
        IReadOnlyList<SteamFriendEntry> entries = listIncluded
            ? await api.GetFriendListAsync(token, apiKey, steamId, ct)
            : known.Select(account => new SteamFriendEntry(account.ExternalId, account.FriendSinceUtc)).ToArray();
        var summaries = (await api.GetPlayerSummariesAsync(token, apiKey, entries.Select(entry => entry.SteamId).ToArray(), ct))
            .ToDictionary(summary => summary.SteamId, StringComparer.Ordinal);
        var friends = new List<FriendIdentity>(entries.Count);
        var presence = new List<FriendPresence>(entries.Count);
        foreach (var entry in entries)
        {
            summaries.TryGetValue(entry.SteamId, out var summary);
            var name = string.IsNullOrWhiteSpace(summary?.PersonaName)
                ? known.FirstOrDefault(account => account.ExternalId == entry.SteamId)?.DisplayName ?? entry.SteamId
                : summary.PersonaName;
            friends.Add(new FriendIdentity(Provider, entry.SteamId, name, summary?.AvatarUrl, summary?.ProfileUrl, entry.FriendSinceUtc));
            if (summary is not null) presence.Add(ToPresence(summary));
        }
        await NameGamesAsync(presence, ct);
        return new FriendSourceResult(Provider, steamId, FriendListState.Complete, friends, presence, listIncluded);
    }

    // Steam names a friend's Steam game only by its id: its store name is read once per game and kept for the session.
    private readonly Dictionary<string, string?> _gameNames = new(StringComparer.Ordinal);

    private async Task NameGamesAsync(List<FriendPresence> presence, CancellationToken ct)
    {
        var missing = presence.Where(state => state.GameTitle is null && state.GameId is not null).Select(state => state.GameId!)
            .Distinct(StringComparer.Ordinal).Where(appId => !_gameNames.ContainsKey(appId)).Take(12).ToArray();
        if (missing.Length > 0)
        {
            using var gate = new SemaphoreSlim(6, 6);
            var lookups = missing.Select(async appId =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    return (AppId: appId, Found: true, Name: await api.GetAppNameAsync(appId, ct).ConfigureAwait(false));
                }
                catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException or InvalidOperationException)
                {
                    return (AppId: appId, Found: false, Name: (string?)null);
                }
                finally { gate.Release(); }
            }).ToArray();
            foreach (var result in await Task.WhenAll(lookups))
                if (result.Found) _gameNames[result.AppId] = result.Name;
        }
        for (var index = 0; index < presence.Count; index++)
            if (presence[index] is { GameTitle: null, GameId: { } appId } state && _gameNames.GetValueOrDefault(appId) is { } name)
                presence[index] = state with { GameTitle = name };
    }

    internal static FriendPresence ToPresence(SteamPlayerSummary summary)
    {
        // a hidden profile always reads as offline: that is not known, not "offline"
        var hidden = summary.Visibility is > 0 and < 3 && summary.PersonaState == 0 && summary.GameName is null;
        var availability = summary.GameName is not null || summary.GameId is not null ? FriendAvailability.Playing : summary.PersonaState switch
        {
            1 or 5 or 6 => FriendAvailability.Online,
            2 => FriendAvailability.Busy,
            3 or 4 => FriendAvailability.Away,
            _ => hidden ? FriendAvailability.Unknown : FriendAvailability.Offline
        };
        var lastOnline = availability >= FriendAvailability.Away ? DateTimeOffset.UtcNow : summary.LastLogOffUtc;
        return new FriendPresence(FriendProviders.Steam, summary.SteamId, availability, summary.GameName, summary.GameId, LastOnlineUtc: lastOnline);
    }

    private FriendSourceResult Failure(Exception error) => error switch
    {
        ProviderConnectionRequiredException => FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, Text("FriendsStateSteamReconnect")),
        _ => FriendSourceResult.Failed(Provider, FriendListState.Unavailable, error is HttpRequestException or InvalidOperationException
            ? Text("FriendsStateUnavailable") : error.Message)
    };

    private FriendSourceResult Unavailable() =>
        FriendSourceResult.Failed(Provider, FriendListState.Unavailable, Text("FriendsStateUnavailable"));

    private static string Text(string key) => LocalizationService.TranslateKey(key);
}
