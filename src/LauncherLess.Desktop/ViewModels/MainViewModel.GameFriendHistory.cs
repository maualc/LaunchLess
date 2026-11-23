using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Friends;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace LauncherLess.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    internal sealed record FriendPlayHistory(FriendEntry Friend, int Minutes)
    {
        public string Playtime => LocalizationService.FormatKey("DesktopGameFriendPlaytime",
            (Minutes / 60d).ToString("0.0", CultureInfo.CurrentCulture));
    }

    private readonly Dictionary<(string Profile, string Owner, uint App, string Friend), (DateTimeOffset At, int? Minutes)> _friendPlayHistory = [];

    internal async Task<(IReadOnlyList<FriendPlayHistory> Entries, int Checked, bool HasMore)> GetSteamFriendPlayHistoryAsync(
        SteamWebApiClient api, uint appId, int offset, CancellationToken token)
    {
        if (Friends is null) return ([], 0, false);
        var profile = await _store.GetActiveLocalProfileIdAsync(token);
        string? owner, key, webToken;
        try
        {
            var session = await _steamWebSessions.GetAsync(token);
            owner = session?.AccountId ?? await _steamCredentials.GetSteamIdAsync(token);
            key = session is null ? await _steamCredentials.GetApiKeyAsync(token) : null;
            webToken = session?.AuthorizationToken;
        }
        catch (CryptographicException) { return ([], 0, false); }
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(key) && string.IsNullOrWhiteSpace(webToken)) return ([], 0, false);

        var stored = await _store.GetFriendPeopleAsync(token);
        var allowed = stored.SelectMany(person => person.Accounts)
            .Where(account => account.Provider == FriendProviders.Steam && account.OwnerAccountId == owner)
            .Select(account => account.Id).ToHashSet();
        const int batchSize = 24;
        var contacts = Friends.Friends.SelectMany(friend => friend.Accounts
                .Where(account => account.Provider == FriendProviders.Steam && allowed.Contains(account.AccountId))
                .Select(account => (Friend: friend, account.ExternalId)))
            .DistinctBy(contact => contact.ExternalId).OrderBy(contact => contact.ExternalId, StringComparer.Ordinal)
            .Skip(offset).Take(batchSize + 1).ToArray();
        using var gate = new SemaphoreSlim(4);
        var results = await Task.WhenAll(contacts.Take(batchSize).Select(async contact =>
        {
            var cacheKey = (profile, owner, appId, contact.ExternalId);
            if (!_friendPlayHistory.TryGetValue(cacheKey, out var cached) || DateTimeOffset.UtcNow - cached.At > TimeSpan.FromMinutes(20))
            {
                await gate.WaitAsync(token);
                try
                {
                    var minutes = await api.GetFriendPlaytimeAsync(webToken, key, contact.ExternalId, appId, token);
                    cached = (DateTimeOffset.UtcNow, minutes);
                    if (_friendPlayHistory.Count >= 512) _friendPlayHistory.Clear();
                    _friendPlayHistory[cacheKey] = cached;
                }
                catch (Exception error) when (error is HttpRequestException or InvalidOperationException or JsonException) { return null; }
                finally { gate.Release(); }
            }
            return cached.Minutes is > 0 ? new FriendPlayHistory(contact.Friend, cached.Minutes.Value) : null;
        }));
        var entries = results.OfType<FriendPlayHistory>().OrderByDescending(entry => entry.Minutes)
            .DistinctBy(entry => entry.Friend.PersonId).ToArray();
        return (entries, Math.Min(contacts.Length, batchSize), contacts.Length > batchSize);
    }
}
