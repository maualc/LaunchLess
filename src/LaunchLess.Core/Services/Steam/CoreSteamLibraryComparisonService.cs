using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;

namespace LaunchLess.Core.Services.Steam;

/// <summary>
/// One game entry in a Steam library comparison between the local user and a Steam friend.
/// </summary>
public sealed record SteamLibraryComparisonEntry(
    uint AppId,
    string Title,
    double YourHours,
    double FriendHours,
    long? LocalGameId = null,
    string? CoverUrl = null)
{
    public string FallbackSteamCoverUrl =>
        $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{AppId.ToString(CultureInfo.InvariantCulture)}/library_600x900.jpg";
}

/// <summary>
/// Result of comparing the local Steam library in <see cref="LibraryStore"/> against a friend's Steam library.
/// </summary>
public sealed record SteamLibraryComparisonResult(
    string FriendSteamId,
    string? FriendName,
    bool IsFriendLibraryPrivate,
    int YourTotalCount,
    int FriendTotalCount,
    IReadOnlyList<SteamLibraryComparisonEntry> SharedGames,
    IReadOnlyList<SteamLibraryComparisonEntry> OnlyYou,
    IReadOnlyList<SteamLibraryComparisonEntry> OnlyFriend);

/// <summary>
/// Playtime recorded by a Steam friend for a specific Steam game.
/// </summary>
public sealed record SteamGameFriendHistoryEntry(
    long PersonId,
    string FriendSteamId,
    string FriendName,
    string? AvatarPath,
    int MinutesPlayed)
{
    public double HoursPlayed => Math.Round(MinutesPlayed / 60.0, 1, MidpointRounding.AwayFromZero);

    public string PlaytimeText => LocalizationService.FormatKey(
        "DesktopGameFriendPlaytime",
        (MinutesPlayed / 60d).ToString("0.0", CultureInfo.CurrentCulture));
}

/// <summary>
/// Paginated Steam friend playtime history for a single game.
/// </summary>
public sealed record SteamGameFriendHistoryResult(
    uint AppId,
    IReadOnlyList<SteamGameFriendHistoryEntry> Entries,
    int CheckedCount,
    bool HasMore);

/// <summary>
/// Cross-platform Steam library comparison and per-game friend playtime history service.
/// </summary>
public sealed class CoreSteamLibraryComparisonService(
    LibraryStore store,
    CoreSteamWebApiClient api,
    CoreSteamCredentialStore credentials,
    CoreFriendsService? friends = null)
{
    private const int DefaultHistoryBatchSize = 24;
    private const int MaxHistoryCacheEntries = 512;
    private static readonly TimeSpan HistoryCacheTtl = TimeSpan.FromMinutes(20);

    private readonly ConcurrentDictionary<(string Profile, string Owner, uint AppId, string FriendId), (DateTimeOffset AtUtc, int? Minutes)> _friendPlayHistory = new();

    /// <summary>
    /// Compares the local Steam library in <see cref="LibraryStore"/> against a Steam friend's owned games,
    /// computing Shared Games (with your hours vs friend's hours), Only You, and Only Friend.
    /// </summary>
    public async Task<SteamLibraryComparisonResult> CompareWithFriendAsync(
        string friendSteamId,
        CancellationToken ct = default)
    {
        if (!CoreSteamCredentialStore.IsValidSteamId64(friendSteamId))
            throw new ArgumentException("A valid 17-digit SteamID64 is required.", nameof(friendSteamId));

        var cleanFriendId = friendSteamId.Trim();
        var (accessToken, apiKey, _) = await ResolveCredentialsAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken) && string.IsNullOrWhiteSpace(apiKey))
            throw new CoreSteamConnectionRequiredException(LocalizationService.TranslateKey("FriendsCompareLibraryReconnect"));

        var localGames = await ReadLocalSteamGamesAsync(ct).ConfigureAwait(false);
        var friendName = await ResolveFriendNameAsync(cleanFriendId, ct).ConfigureAwait(false);

        var friendGames = await api.GetComparisonLibraryAsync(accessToken, apiKey, cleanFriendId, ownLibrary: false, ct).ConfigureAwait(false);
        if (friendGames is null)
        {
            var onlyYouPrivate = localGames.Values
                .Select(local => new SteamLibraryComparisonEntry(
                    local.AppId,
                    local.Title,
                    ToHours(local.PlaytimeSeconds),
                    0d,
                    local.LocalGameId,
                    local.CoverUrl))
                .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.AppId)
                .ToArray();

            return new SteamLibraryComparisonResult(
                cleanFriendId,
                friendName,
                IsFriendLibraryPrivate: true,
                YourTotalCount: localGames.Count,
                FriendTotalCount: 0,
                SharedGames: [],
                OnlyYou: onlyYouPrivate,
                OnlyFriend: []);
        }

        var sharedAppIds = localGames.Keys.Where(friendGames.ContainsKey).ToArray();
        var onlyYouAppIds = localGames.Keys.Where(id => !friendGames.ContainsKey(id)).ToArray();
        var onlyFriendAppIds = friendGames.Keys.Where(id => !localGames.ContainsKey(id)).ToArray();

        // Fetch friend playtime for shared games (and for Only Friend too when total is reasonable).
        var playtimeTargets = friendGames.Count <= 250
            ? friendGames.Keys.ToArray()
            : sharedAppIds;

        IReadOnlyDictionary<uint, int> friendPlaytimes = new Dictionary<uint, int>();
        if (playtimeTargets.Length > 0)
        {
            try
            {
                friendPlaytimes = await api.GetFriendPlaytimeAsync(accessToken, apiKey, cleanFriendId, playtimeTargets, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
            {
                // Keep comparison working even if playtime lookup fails or is private.
            }
        }

        var shared = sharedAppIds
            .Select(appId =>
            {
                var local = localGames[appId];
                var title = !string.IsNullOrWhiteSpace(local.Title)
                    ? local.Title
                    : !string.IsNullOrWhiteSpace(friendGames[appId])
                        ? friendGames[appId]
                        : LocalizationService.FormatKey("FriendsCompareLibraryUnknownGame", appId);
                var friendMinutes = friendPlaytimes.GetValueOrDefault(appId, 0);
                return new SteamLibraryComparisonEntry(
                    appId,
                    title,
                    ToHours(local.PlaytimeSeconds),
                    ToHoursFromMinutes(friendMinutes),
                    local.LocalGameId,
                    local.CoverUrl);
            })
            .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.AppId)
            .ToArray();

        var onlyYou = onlyYouAppIds
            .Select(appId =>
            {
                var local = localGames[appId];
                return new SteamLibraryComparisonEntry(
                    appId,
                    local.Title,
                    ToHours(local.PlaytimeSeconds),
                    0d,
                    local.LocalGameId,
                    local.CoverUrl);
            })
            .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.AppId)
            .ToArray();

        var onlyFriend = onlyFriendAppIds
            .Select(appId =>
            {
                var rawTitle = friendGames[appId];
                var title = !string.IsNullOrWhiteSpace(rawTitle)
                    ? rawTitle
                    : LocalizationService.FormatKey("FriendsCompareLibraryUnknownGame", appId);
                var friendMinutes = friendPlaytimes.GetValueOrDefault(appId, 0);
                return new SteamLibraryComparisonEntry(
                    appId,
                    title,
                    0d,
                    ToHoursFromMinutes(friendMinutes),
                    LocalGameId: null,
                    CoverUrl: null);
            })
            .OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.AppId)
            .ToArray();

        return new SteamLibraryComparisonResult(
            cleanFriendId,
            friendName,
            IsFriendLibraryPrivate: false,
            YourTotalCount: localGames.Count,
            FriendTotalCount: friendGames.Count,
            SharedGames: shared,
            OnlyYou: onlyYou,
            OnlyFriend: onlyFriend);
    }

    /// <summary>
    /// Reads Steam friends' playtime history for a given library <see cref="Game"/>.
    /// </summary>
    public Task<SteamGameFriendHistoryResult> GetFriendHistoryForGameAsync(
        Game game,
        int offset = 0,
        int batchSize = DefaultHistoryBatchSize,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        var appId = ExtractSteamAppId(game);
        if (appId is null)
            return Task.FromResult(new SteamGameFriendHistoryResult(0, [], 0, HasMore: false));

        return GetFriendHistoryForAppIdAsync(appId.Value, offset, batchSize, ct);
    }

    /// <summary>
    /// Reads Steam friends' playtime history for a specific Steam AppID, using a 20-minute cache
    /// and bounded concurrency.
    /// </summary>
    public async Task<SteamGameFriendHistoryResult> GetFriendHistoryForAppIdAsync(
        uint appId,
        int offset = 0,
        int batchSize = DefaultHistoryBatchSize,
        CancellationToken ct = default)
    {
        if (appId == 0)
            return new SteamGameFriendHistoryResult(0, [], 0, HasMore: false);
        if (offset < 0) offset = 0;
        if (batchSize <= 0) batchSize = DefaultHistoryBatchSize;

        var profile = await store.GetActiveLocalProfileIdAsync(ct).ConfigureAwait(false);
        var (webToken, apiKey, owner) = await ResolveCredentialsAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(owner) || (string.IsNullOrWhiteSpace(webToken) && string.IsNullOrWhiteSpace(apiKey)))
            return new SteamGameFriendHistoryResult(appId, [], 0, HasMore: false);

        var storedPeople = await store.GetFriendPeopleAsync(ct).ConfigureAwait(false);
        var contacts = storedPeople
            .Where(person => !person.IsHidden)
            .SelectMany(person => person.Accounts
                .Where(account => string.Equals(account.Provider, CoreFriendProviders.Steam, StringComparison.Ordinal)
                    && string.Equals(account.OwnerAccountId, owner, StringComparison.Ordinal)
                    && CoreSteamCredentialStore.IsValidSteamId64(account.ExternalId))
                .Select(account => new FriendContact(
                    person.Id,
                    account.ExternalId,
                    !string.IsNullOrWhiteSpace(person.Nickname) ? person.Nickname! : account.DisplayName,
                    account.AvatarPath)))
            .DistinctBy(contact => contact.SteamId, StringComparer.Ordinal)
            .OrderBy(contact => contact.SteamId, StringComparer.Ordinal)
            .Skip(offset)
            .Take(batchSize + 1)
            .ToArray();

        if (contacts.Length == 0)
            return new SteamGameFriendHistoryResult(appId, [], 0, HasMore: false);

        var pageContacts = contacts.Take(batchSize).ToArray();
        using var gate = new SemaphoreSlim(4, 4);
        var results = await Task.WhenAll(pageContacts.Select(async contact =>
        {
            var cacheKey = (profile, owner, appId, contact.SteamId);
            if (!_friendPlayHistory.TryGetValue(cacheKey, out var cached) || DateTimeOffset.UtcNow - cached.AtUtc > HistoryCacheTtl)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var minutes = await api.GetFriendPlaytimeAsync(webToken, apiKey, contact.SteamId, appId, ct).ConfigureAwait(false);
                    cached = (DateTimeOffset.UtcNow, minutes);
                    if (_friendPlayHistory.Count >= MaxHistoryCacheEntries)
                        _friendPlayHistory.Clear();
                    _friendPlayHistory[cacheKey] = cached;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException)
                {
                    return null;
                }
                finally
                {
                    gate.Release();
                }
            }

            return cached.Minutes is > 0
                ? new SteamGameFriendHistoryEntry(contact.PersonId, contact.SteamId, contact.DisplayName, contact.AvatarPath, cached.Minutes.Value)
                : null;
        })).ConfigureAwait(false);

        var entries = results
            .OfType<SteamGameFriendHistoryEntry>()
            .OrderByDescending(entry => entry.MinutesPlayed)
            .ThenBy(entry => entry.FriendName, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(entry => entry.PersonId)
            .ToArray();

        return new SteamGameFriendHistoryResult(
            appId,
            entries,
            CheckedCount: pageContacts.Length,
            HasMore: contacts.Length > batchSize);
    }

    internal static uint? ExtractSteamAppId(Game game)
    {
        foreach (var copy in game.SourceCopies)
        {
            if (string.Equals(copy.Store, "Steam", StringComparison.OrdinalIgnoreCase)
                && uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId)
                && appId > 0)
            {
                return appId;
            }
        }

        return null;
    }

    private async Task<Dictionary<uint, LocalSteamGame>> ReadLocalSteamGamesAsync(CancellationToken ct)
    {
        var games = await store.GetGamesAsync(string.Empty, "all", LibraryStore.AllCollectionsId, ct).ConfigureAwait(false);
        var map = new Dictionary<uint, LocalSteamGame>();
        foreach (var game in games)
        {
            foreach (var copy in game.SourceCopies)
            {
                if (!string.Equals(copy.Store, "Steam", StringComparison.OrdinalIgnoreCase)) continue;
                if (!uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) || appId == 0) continue;

                var playtimeSeconds = Math.Max(copy.PlaytimeSeconds, game.PlaytimeSeconds);
                if (!map.TryGetValue(appId, out var existing) || playtimeSeconds > existing.PlaytimeSeconds)
                    map[appId] = new LocalSteamGame(appId, game.Title, playtimeSeconds, game.Id, game.CoverPath);
            }
        }

        return map;
    }

    private async Task<string?> ResolveFriendNameAsync(string friendSteamId, CancellationToken ct)
    {
        if (friends is not null)
        {
            foreach (var entry in friends.Friends)
            {
                var account = entry.Accounts.FirstOrDefault(a =>
                    string.Equals(a.Provider, CoreFriendProviders.Steam, StringComparison.Ordinal)
                    && string.Equals(a.ExternalId, friendSteamId, StringComparison.Ordinal));
                if (account is not null)
                    return entry.HasNickname && entry.Name != account.DisplayName
                        ? $"{entry.Name} ({account.DisplayName})"
                        : account.DisplayName;
            }
        }

        var people = await store.GetFriendPeopleAsync(ct).ConfigureAwait(false);
        foreach (var person in people)
        {
            var account = person.Accounts.FirstOrDefault(a =>
                string.Equals(a.Provider, CoreFriendProviders.Steam, StringComparison.Ordinal)
                && string.Equals(a.ExternalId, friendSteamId, StringComparison.Ordinal));
            if (account is not null)
                return !string.IsNullOrWhiteSpace(person.Nickname) ? person.Nickname : account.DisplayName;
        }

        return null;
    }

    private async Task<(string? AccessToken, string? ApiKey, string? OwnerSteamId)> ResolveCredentialsAsync(CancellationToken ct)
    {
        var method = await credentials.GetActiveMethodAsync(ct).ConfigureAwait(false);
        CoreSteamWebSession? session = null;
        if (!string.Equals(method, "api", StringComparison.OrdinalIgnoreCase))
        {
            try { session = await credentials.GetWebSessionAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        }

        if (session is not null)
            return (session.AuthorizationToken, null, session.AccountId);

        string? apiKey = null;
        try { apiKey = await credentials.GetApiKeyAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { }

        var steamId = await credentials.GetSteamIdAsync(ct).ConfigureAwait(false);
        return (null, apiKey, steamId);
    }

    private static double ToHours(long seconds) =>
        seconds <= 0 ? 0d : Math.Round(seconds / 3600.0, 1, MidpointRounding.AwayFromZero);

    private static double ToHoursFromMinutes(int minutes) =>
        minutes <= 0 ? 0d : Math.Round(minutes / 60.0, 1, MidpointRounding.AwayFromZero);

    private sealed record LocalSteamGame(uint AppId, string Title, long PlaytimeSeconds, long LocalGameId, string? CoverUrl);
    private sealed record FriendContact(long PersonId, string SteamId, string DisplayName, string? AvatarPath);
}
