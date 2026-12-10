using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Cross-platform Steam friend source reading via Steam Web Session (including private friend lists)
/// or Steam Web API key, plus Steam friend achievement counts, playtimes, and library comparisons.
/// </summary>
public sealed class CoreSteamFriendSource(
    CoreSteamWebApiClient api,
    CoreSteamCredentialStore credentials,
    Func<CoreSteamWebSession, CancellationToken, Task<CoreSteamWebSession?>>? renewWebSession = null) : ICoreFriendSource
{
    private readonly ConcurrentDictionary<string, string?> _gameNames = new(StringComparer.Ordinal);
    internal CoreSteamCommunityFriendsClient Community { get; init; } = new();

    public string Provider => CoreFriendProviders.Steam;
    public bool Experimental => false;

    public async Task<FriendSourceResult> ReadAsync(
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct = default)
    {
        var method = await credentials.GetActiveMethodAsync(ct).ConfigureAwait(false);
        CoreSteamWebSession? session = null;
        if (!string.Equals(method, "api", StringComparison.OrdinalIgnoreCase))
        {
            try { session = await credentials.GetWebSessionAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        }

        if (session is null && string.Equals(method, "web", StringComparison.OrdinalIgnoreCase))
            return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, Text("FriendsStateSteamReconnect"));

        string? apiKey = null;
        string? steamId = session?.AccountId;
        if (session is null)
        {
            try { apiKey = await credentials.GetApiKeyAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { }
            steamId = await credentials.GetSteamIdAsync(ct).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(steamId) || (session is null && string.IsNullOrWhiteSpace(apiKey)))
            return FriendSourceResult.Failed(Provider, FriendListState.NotConnected);

        var ownerKnown = known.Where(account => string.Equals(account.OwnerAccountId, steamId, StringComparison.Ordinal)).ToArray();
        try
        {
            return await ReadWithAsync(session, apiKey, steamId, mode, ownerKnown, ct).ConfigureAwait(false);
        }
        catch (CoreSteamConnectionRequiredException) when (session is not null && renewWebSession is not null)
        {
            CoreSteamWebSession? renewed;
            try { renewed = await renewWebSession(session, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (CoreSteamConnectionRequiredException ex) { return Failure(ex); }
            catch (Exception) { return Unavailable(); }

            if (renewed is null || !string.Equals(renewed.AccountId, session.AccountId, StringComparison.Ordinal))
                return FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, Text("FriendsStateSteamReconnect"));

            await credentials.SaveWebSessionAsync(renewed, ct).ConfigureAwait(false);
            try { return await ReadWithAsync(renewed, null, steamId, mode, ownerKnown, ct).ConfigureAwait(false); }
            catch (CoreSteamConnectionRequiredException) { return Unavailable(); }
            catch (Exception retryError) when (retryError is not OperationCanceledException) { return Failure(retryError); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failure(ex);
        }
    }

    public async Task<(int Unlocked, int Total)?> GetFriendAchievementsAsync(
        string friendSteamId,
        uint appId,
        CancellationToken ct = default)
    {
        var (token, apiKey, _) = await ResolveCredentialsAsync(ct).ConfigureAwait(false);
        if (token is null && string.IsNullOrWhiteSpace(apiKey))
            return null;
        try
        {
            return await api.GetPlayerAchievementCountAsync(token, apiKey, friendSteamId, appId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<int?> GetFriendPlaytimeAsync(string friendSteamId, uint appId, CancellationToken ct = default)
    {
        var (token, apiKey, _) = await ResolveCredentialsAsync(ct).ConfigureAwait(false);
        if (token is null && string.IsNullOrWhiteSpace(apiKey))
            return null;
        try
        {
            return await api.GetFriendPlaytimeAsync(token, apiKey, friendSteamId, appId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            return null;
        }
    }

    public async Task<IReadOnlyDictionary<uint, string>?> GetComparisonLibraryAsync(
        string? friendSteamId,
        CancellationToken ct = default)
    {
        CoreSteamWebSession? session = null;
        if (!string.Equals(await credentials.GetActiveMethodAsync(ct).ConfigureAwait(false), "api", StringComparison.OrdinalIgnoreCase))
        {
            try { session = await credentials.GetWebSessionAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        }

        var ownLibrary = friendSteamId is null;
        if (session is not null)
        {
            try
            {
                return await api.GetComparisonLibraryAsync(session.AuthorizationToken, null, friendSteamId ?? session.AccountId, ownLibrary, ct).ConfigureAwait(false);
            }
            catch (CoreSteamConnectionRequiredException)
            {
                // Fall back to saved API key if it matches the active Steam account.
            }
        }

        string? apiKey = null;
        try { apiKey = await credentials.GetApiKeyAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }

        var owner = await credentials.GetSteamIdAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(apiKey)
            || (session is not null && !string.Equals(owner, session.AccountId, StringComparison.Ordinal)))
        {
            throw new CoreSteamConnectionRequiredException(Text("FriendsCompareLibraryReconnect"));
        }

        return await api.GetComparisonLibraryAsync(null, apiKey, friendSteamId ?? owner, ownLibrary, ct).ConfigureAwait(false);
    }

    private async Task<(string? AccessToken, string? ApiKey, string? SteamId)> ResolveCredentialsAsync(CancellationToken ct)
    {
        CoreSteamWebSession? session = null;
        try { session = await credentials.GetWebSessionAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }

        if (session is not null)
            return (session.AuthorizationToken, null, session.AccountId);

        string? apiKey = null;
        try { apiKey = await credentials.GetApiKeyAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }

        var steamId = await credentials.GetSteamIdAsync(ct).ConfigureAwait(false);
        return (null, apiKey, steamId);
    }

    private async Task<FriendSourceResult> ReadWithAsync(
        CoreSteamWebSession? session,
        string? apiKey,
        string steamId,
        FriendReadMode mode,
        IReadOnlyCollection<StoredFriendAccount> known,
        CancellationToken ct)
    {
        var listIncluded = mode == FriendReadMode.Full || known.Count == 0;
        IReadOnlyList<CoreSteamFriendEntry> entries;
        try
        {
            entries = listIncluded
                ? await api.GetFriendListAsync(session?.AuthorizationToken, apiKey, steamId, ct).ConfigureAwait(false)
                : known.Select(account => new CoreSteamFriendEntry(account.ExternalId, account.FriendSinceUtc)).ToArray();
        }
        catch (Exception error) when (session is not null && CanUseCommunity(error))
        {
            var community = await Community.ReadAsync(session, ct).ConfigureAwait(false);
            var communityEntries = community.Select(friend => new CoreSteamFriendEntry(friend.SteamId, null)).ToArray();
            return await BuildResultAsync(steamId, communityEntries, community, known, listIncluded: true, ct).ConfigureAwait(false);
        }

        IReadOnlyList<CoreSteamPlayerSummary> summaries;
        try
        {
            summaries = await api.GetPlayerSummariesAsync(session?.AuthorizationToken, apiKey, entries.Select(e => e.SteamId).ToArray(), ct)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException)
        {
            if (!listIncluded) throw;
            // Profile or presence failures must not discard a successfully fetched list.
            summaries = [];
            if (session is not null && CanUseCommunity(error))
            {
                try { summaries = await Community.ReadAsync(session, ct).ConfigureAwait(false); }
                catch (Exception fallback) when (fallback is HttpRequestException or InvalidOperationException or JsonException) { }
            }
        }

        return await BuildResultAsync(steamId, entries, summaries, known, listIncluded, ct).ConfigureAwait(false);
    }

    private static bool CanUseCommunity(Exception error) => error is InvalidOperationException
        || error is HttpRequestException { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.NotFound };

    private async Task<FriendSourceResult> BuildResultAsync(
        string steamId,
        IReadOnlyList<CoreSteamFriendEntry> entries,
        IReadOnlyList<CoreSteamPlayerSummary> profiles,
        IReadOnlyCollection<StoredFriendAccount> known,
        bool listIncluded,
        CancellationToken ct)
    {
        var summaries = profiles.DistinctBy(s => s.SteamId).ToDictionary(s => s.SteamId, StringComparer.Ordinal);
        var existing = known.ToDictionary(account => account.ExternalId, StringComparer.Ordinal);

        var friends = new List<FriendIdentity>(entries.Count);
        var presence = new List<FriendPresence>(entries.Count);
        foreach (var entry in entries.DistinctBy(e => e.SteamId))
        {
            summaries.TryGetValue(entry.SteamId, out var summary);
            existing.TryGetValue(entry.SteamId, out var saved);
            var name = string.IsNullOrWhiteSpace(summary?.PersonaName)
                ? saved?.DisplayName ?? entry.SteamId
                : summary.PersonaName;
            friends.Add(new FriendIdentity(Provider, entry.SteamId, name,
                summary?.AvatarUrl ?? saved?.AvatarUrl, summary?.ProfileUrl ?? saved?.ProfileUrl,
                entry.FriendSinceUtc ?? saved?.FriendSinceUtc));
            if (summary is not null)
                presence.Add(ToPresence(summary));
        }

        await NameGamesAsync(presence, ct).ConfigureAwait(false);
        return new FriendSourceResult(Provider, steamId, FriendListState.Complete, friends, presence, listIncluded);
    }

    private async Task NameGamesAsync(List<FriendPresence> presence, CancellationToken ct)
    {
        var missing = presence
            .Where(state => state.GameTitle is null && state.GameId is not null)
            .Select(state => state.GameId!)
            .Distinct(StringComparer.Ordinal)
            .Where(appId => !_gameNames.ContainsKey(appId))
            .Take(12)
            .ToArray();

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
                catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
                {
                    return (AppId: appId, Found: false, Name: (string?)null);
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            foreach (var result in await Task.WhenAll(lookups).ConfigureAwait(false))
            {
                if (result.Found)
                    _gameNames[result.AppId] = result.Name;
            }
        }

        for (var i = 0; i < presence.Count; i++)
        {
            if (presence[i] is { GameTitle: null, GameId: { } appId } state
                && _gameNames.TryGetValue(appId, out var name)
                && !string.IsNullOrWhiteSpace(name))
            {
                presence[i] = state with { GameTitle = name };
            }
        }
    }

    internal static FriendPresence ToPresence(CoreSteamPlayerSummary summary)
    {
        var hidden = summary.Visibility is > 0 and < 3 && summary.PersonaState == 0 && summary.GameName is null;
        var availability = summary.GameName is not null || summary.GameId is not null
            ? FriendAvailability.Playing
            : summary.PersonaState switch
            {
                1 or 5 or 6 => FriendAvailability.Online,
                2 => FriendAvailability.Busy,
                3 or 4 => FriendAvailability.Away,
                _ => hidden ? FriendAvailability.Unknown : FriendAvailability.Offline
            };
        var lastOnline = availability >= FriendAvailability.Away ? DateTimeOffset.UtcNow : summary.LastLogOffUtc;
        return new FriendPresence(CoreFriendProviders.Steam, summary.SteamId, availability, summary.GameName, summary.GameId, LastOnlineUtc: lastOnline);
    }

    private FriendSourceResult Failure(Exception ex) => ex switch
    {
        CoreSteamConnectionRequiredException => FriendSourceResult.Failed(Provider, FriendListState.NeedsReconnect, Text("FriendsStateSteamReconnect")),
        _ => FriendSourceResult.Failed(Provider, FriendListState.Unavailable,
            ex is HttpRequestException or InvalidOperationException ? Text("FriendsStateUnavailable") : ex.Message)
    };

    private FriendSourceResult Unavailable() =>
        FriendSourceResult.Failed(Provider, FriendListState.Unavailable, Text("FriendsStateUnavailable"));

    private static string Text(string key) => LocalizationService.TranslateKey(key);
}
