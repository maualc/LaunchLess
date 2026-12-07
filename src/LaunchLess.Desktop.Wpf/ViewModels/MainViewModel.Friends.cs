using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Authentication;
using LaunchLess.Desktop.Services.Friends;
using LaunchLess.Desktop.Models.Friends;
using System.Net.Http;

namespace LaunchLess.Desktop.ViewModels;

// The friends of the connected platforms, shared by the desktop panel and Console.
public sealed partial class MainViewModel
{
    private static readonly HttpClient FriendsHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    public FriendsService Friends { get; private set; } = null!;

    internal Task<SteamWebSessionCandidate?> GetSteamChatSessionAsync(CancellationToken ct) =>
        _steamWebSessions.GetAsync(ct);

    internal async Task<SteamWebSessionCandidate?> GetSteamFriendChatSessionAsync(FriendAccountEntry friend, CancellationToken ct)
    {
        var session = await _steamWebSessions.GetAsync(ct);
        if (session is null || friend.Provider != FriendProviders.Steam || friend.ExternalId == session.AccountId)
            return null;

        var people = await _store.GetFriendPeopleAsync(ct);
        return people.SelectMany(person => person.Accounts).Any(account => account.Id == friend.AccountId
            && account.Provider == FriendProviders.Steam && account.ExternalId == friend.ExternalId
            && account.OwnerAccountId == session.AccountId) ? session : null;
    }

    internal async Task<IReadOnlyList<string>> GetSteamFriendChatProfileIdsAsync(SteamWebSessionCandidate session, CancellationToken ct)
    {
        var profiles = new List<string> { session.ProfileId };
        using var storefronts = new Services.Storefronts.StorefrontSessionManager(_store);
        var saved = await storefronts.TryGetSavedProfileIdAsync(FriendProviders.Steam, ct);
        if (!string.IsNullOrWhiteSpace(saved) && !profiles.Contains(saved, StringComparer.Ordinal))
            profiles.Add(saved);
        if (!profiles.Contains("default", StringComparer.Ordinal))
            profiles.Add("default");
        return profiles;
    }

    /// <summary>The friends playing the selected game right now, for its page.</summary>
    public System.Collections.ObjectModel.ObservableCollection<Models.Friends.FriendEntry> SelectedGameFriendsPlaying { get; } = [];

    /// <summary>"Lucía is playing now", "Lucía and 2 more friends are playing now", or empty.</summary>
    public string SelectedGameFriendsLabel { get; private set; } = "";

    private void UpdateSelectedGameFriends()
    {
        var playing = SelectedGame is { } game && Friends is { } friends ? friends.PlayingIn(game.Id) : [];
        if (SelectedGameFriendsPlaying.SequenceEqual(playing)) return;
        SelectedGameFriendsPlaying.Clear();
        foreach (var friend in playing) SelectedGameFriendsPlaying.Add(friend);
        SelectedGameFriendsLabel = playing.Count switch
        {
            0 => "",
            1 => LocalizationService.FormatKey("FriendsPlayingThisOne", playing[0].Name),
            _ => LocalizationService.FormatKey("FriendsPlayingThisMany", playing[0].Name, playing.Count - 1)
        };
        OnPropertyChanged(nameof(SelectedGameFriendsLabel));
    }

    /// <summary>Creates the friends list with the platforms the library can read without a window; the others are added later.</summary>
    public void InitializeFriends(SteamWebApiClient steamApi)
    {
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabaseLocation))!, "Media", "Friends");
        Friends = new FriendsService(_store,
        [
            new SteamFriendSource(steamApi, _steamWebSessions, _steamCredentials, () => RenewSteamSessionAsync),
            new EpicFriendSource(EpicApi, _epicSessions)
        ], new FriendAvatarCache(folder, FriendsHttp));
        Friends.Changed += (_, _) =>
        {
            UpdateSelectedGameFriends();
            UpdateConnectionFriendCounts();
        };
        PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SelectedGame)) UpdateSelectedGameFriends(); };
    }

    private void UpdateConnectionFriendCounts()
    {
        foreach (var card in ConnectionCards)
            card.SetImportedFriendsCount(card.ActiveAccountId is { } owner ? Friends?.CountImported(card.Provider, owner) : null);
    }
}
