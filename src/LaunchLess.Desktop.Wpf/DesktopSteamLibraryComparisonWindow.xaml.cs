using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services.Friends;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;

namespace LaunchLess.Desktop;

public partial class DesktopSteamLibraryComparisonWindow : Window
{
    private readonly SteamFriendSource _steam;
    private readonly CancellationTokenSource _lifetime;
    private readonly FriendOption[] _friends;
    private readonly ObservableCollection<Participant> _participants = [];
    private readonly Dictionary<uint, Game> _localGames = [];
    private ComparisonGame[] _games = [];
    private ComparisonGame[] _visibleGames = [];
    private ComparisonGame? _selectedGame;
    private int _libraryCount;
    private int _coverColumns = 1;

    internal DesktopSteamLibraryComparisonWindow(Window owner, SteamFriendSource steam, FriendEntry friend,
        FriendAccountEntry account, IEnumerable<FriendEntry> friends, IReadOnlyList<Game> libraryGames, CancellationToken exitToken)
    {
        InitializeComponent();
        Owner = owner;
        var work = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(owner).Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(owner);
        var topMargin = Math.Max(15, (WindowChrome.GetWindowChrome(owner)?.CaptionHeight ?? 0) + 8);
        Width = Math.Min(1080, Math.Min(owner.ActualWidth - 30, work.Width / dpi.DpiScaleX - 32));
        Height = Math.Min(820, Math.Min(owner.ActualHeight - 2 * topMargin, work.Height / dpi.DpiScaleY - 32));

        _steam = steam;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(exitToken);
        _friends = friends.SelectMany(entry => entry.Accounts.Where(item => item.Provider == FriendProviders.Steam)
                .Select(item => new FriendOption(item.ExternalId, FriendName(entry, item), item.AvatarPath)))
            .DistinctBy(item => item.SteamId)
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        foreach (var game in libraryGames)
            foreach (var copy in game.SourceCopies)
                if (copy.Store == "Steam" && uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId))
                    _localGames.TryAdd(appId, game);

        var own = new Participant(null, Text("FriendsCompareLibraryYou"), Text("FriendsCompareLibraryReading"));
        var first = new Participant(account.ExternalId, FriendName(friend, account), Text("FriendsCompareLibraryReading"), account.AvatarPath);
        _participants.Add(own);
        _participants.Add(first);
        var profiles = CollectionViewSource.GetDefaultView(_participants);
        profiles.Filter = item => item is Participant participant && IsIncluded(participant);
        Participants.ItemsSource = profiles;
        RefreshFriendPicker();
        GameFilter.ItemsSource = new[]
        {
            new FilterOption(OwnershipFilter.All, Text("FriendsCompareLibraryAll")),
            new FilterOption(OwnershipFilter.Shared, Text("FriendsCompareLibraryShared")),
            new FilterOption(OwnershipFilter.Everyone, Text("FriendsCompareLibraryEveryone")),
            new FilterOption(OwnershipFilter.Exclusive, Text("FriendsCompareLibraryExclusive"))
        };
        GameFilter.SelectedIndex = 0;
        Loaded += async (_, _) =>
        {
            CloseButton.Focus();
            await Task.WhenAll(LoadLibraryAsync(own), LoadLibraryAsync(first));
        };
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    private static string FriendName(FriendEntry friend, FriendAccountEntry account) =>
        friend.HasNickname && friend.Name != account.DisplayName
            ? $"{friend.Name} ({account.DisplayName})"
            : account.DisplayName;

    private void RefreshFriendPicker()
    {
        var activeIds = _participants.Select(item => item.SteamId).ToHashSet(StringComparer.Ordinal);
        var available = _friends.Where(item => !activeIds.Contains(item.SteamId)).ToArray();
        FriendPicker.ItemsSource = available;
        FriendPicker.SelectedIndex = available.Length == 0 ? -1 : 0;
        FriendPicker.IsEnabled = available.Length > 0;
    }

    private void FriendPicker_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        AddFriendButton.IsEnabled = FriendPicker.SelectedItem is FriendOption;

    private async void AddFriend_Click(object sender, RoutedEventArgs e)
    {
        if (FriendPicker.SelectedItem is not FriendOption friend) return;
        var participant = new Participant(friend.SteamId, friend.Name, Text("FriendsCompareLibraryReading"), friend.AvatarPath);
        _participants.Add(participant);
        ParticipantScroll.ScrollToRightEnd();
        RefreshFriendPicker();
        FocusFriendPicker();
        UpdateResults();
        await LoadLibraryAsync(participant);
    }

    private void RemoveFriend_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Participant { CanRemove: true } participant }) return;
        _participants.Remove(participant);
        RefreshFriendPicker();
        FocusFriendPicker();
        RebuildComparison();
    }

    private void FocusFriendPicker()
    {
        if (!FriendPicker.Focus()) CloseButton.Focus();
    }

    private async Task LoadLibraryAsync(Participant participant)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(35));
        IReadOnlyDictionary<uint, string>? games = null;
        string status;
        try
        {
            games = await _steam.GetComparisonLibraryAsync(participant.SteamId, request.Token);
            status = games is null
                ? Text("FriendsCompareLibraryHidden")
                : LocalizationService.FormatKey("FriendsCompareLibraryCount", games.Count);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return; }
        catch (ProviderConnectionRequiredException) { status = Text("FriendsCompareLibraryReconnect"); }
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or OperationCanceledException
            or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            status = Text("FriendsCompareLibraryFailed");
        }

        if (_lifetime.IsCancellationRequested) return;
        var index = _participants.IndexOf(participant);
        if (index < 0 || !ReferenceEquals(_participants[index], participant)) return;
        _participants[index] = participant with { Games = games, Status = status, Loading = false };
        RebuildComparison();
    }

    private bool IsIncluded(Participant participant) => participant.SteamId is not null || IncludeOwnLibrary.IsChecked == true;

    private void RebuildComparison()
    {
        var libraries = _participants.Where(item => item.Games is not null && IsIncluded(item)).ToArray();
        _libraryCount = libraries.Length;
        var byAppId = new Dictionary<uint, (string Title, List<string> Owners)>();
        foreach (var library in libraries)
        {
            foreach (var (appId, title) in library.Games!)
            {
                if (!byAppId.TryGetValue(appId, out var game))
                {
                    game = (title, []);
                    byAppId.Add(appId, game);
                }
                else if (game.Title.Length == 0 && title.Length > 0)
                {
                    game.Title = title;
                    byAppId[appId] = game;
                }
                game.Owners.Add(library.Name);
            }
        }
        _games = byAppId.Select(pair => new ComparisonGame(pair.Key,
                pair.Value.Title.Length == 0 ? LocalizationService.FormatKey("FriendsCompareLibraryUnknownGame", pair.Key) : pair.Value.Title,
                string.Join(" · ", pair.Value.Owners), pair.Value.Owners.Count, _localGames.GetValueOrDefault(pair.Key), SelectCover))
            .OrderBy(game => game.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        UpdateResults();
    }

    private void GameSearch_TextChanged(object sender, TextChangedEventArgs e) => UpdateResults();
    private void GameFilter_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateResults();
    private void IncludeOwnLibrary_Changed(object sender, RoutedEventArgs e)
    {
        if (GameList is null) return;
        CollectionViewSource.GetDefaultView(_participants).Refresh();
        RebuildComparison();
    }

    private void GameList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reserve room for the scrollbar so it does not change the number of columns as filters are applied.
        var columns = Math.Clamp((int)((e.NewSize.Width - SystemParameters.VerticalScrollBarWidth) / 158), 1, 6);
        if (_coverColumns == columns) return;
        _coverColumns = columns;
        UpdateCoverRows();
    }

    private void UpdateCoverRows() =>
        GameList.ItemsSource = _visibleGames.Chunk(_coverColumns).Select(row => new CoverRow(row, _coverColumns)).ToArray();

    private void SelectCover(ComparisonGame? game)
    {
        if (ReferenceEquals(_selectedGame, game)) return;
        var previous = _selectedGame;
        _selectedGame = game;
        previous?.SetSelected(false);
        game?.SetSelected(true);
    }

    private void UpdateResults()
    {
        if (GameList is null || GameFilter.SelectedItem is not FilterOption filter) return;
        var search = GameSearch.Text.Trim();
        _visibleGames = _libraryCount < 2 ? [] : _games
            .Where(game => game.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) && (filter.Filter switch
            {
                OwnershipFilter.Shared => game.OwnerCount >= 2,
                OwnershipFilter.Everyone => game.OwnerCount == _libraryCount,
                OwnershipFilter.Exclusive => game.OwnerCount == 1,
                _ => true
            }))
            .ToArray();

        if (_selectedGame is { } selected)
            SelectCover(_visibleGames.FirstOrDefault(game => game.AppId == selected.AppId));
        UpdateCoverRows();
        ResultCount.Text = _libraryCount < 2 ? "" : LocalizationService.FormatKey("FriendsCompareLibraryCount", _visibleGames.Length);
        ResultsMessage.Text = _libraryCount < 2
            ? Text(_participants.Any(item => item.Loading && IsIncluded(item)) ? "FriendsCompareLibraryReading" : "FriendsCompareLibraryNeedTwo")
            : _visibleGames.Length == 0 ? Text("FriendsCompareLibraryNoResults") : "";
    }

    private static string Text(string key) => LocalizationService.TranslateKey(key);

    private enum OwnershipFilter { All, Shared, Everyone, Exclusive }
    private sealed record FriendOption(string SteamId, string Name, string? AvatarPath);
    private sealed record FilterOption(OwnershipFilter Filter, string Name);
    private sealed record CoverRow(ComparisonGame[] Games, int Columns);

    private sealed record ComparisonGame(uint AppId, string Title, string Owners, int OwnerCount, Game? LocalGame,
        Action<ComparisonGame> Select) : INotifyPropertyChanged
    {
        private IReadOnlyList<string>? _artworkSources;
        private bool _isSelected;

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool IsSelected
        {
            get => _isSelected;
            set { if (value) Select(this); }
        }

        public void SetSelected(bool selected)
        {
            if (_isSelected == selected) return;
            _isSelected = selected;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }

        public IReadOnlyList<string> ArtworkSources => _artworkSources ??= ResolveArtwork();

        private string[] ResolveArtwork()
        {
            var appId = AppId.ToString(CultureInfo.InvariantCulture);
            return (LocalGame?.ArtworkCandidates ?? [])
                .Append(GameArtworkResolver.ForSteamApp(appId, "library_600x900.jpg"))
                .Append($"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900.jpg")
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }
    }

    private sealed record Participant(string? SteamId, string Name, string Status, string? AvatarPath = null, bool Loading = true,
        IReadOnlyDictionary<uint, string>? Games = null)
    {
        public string Initials => FriendEntry.InitialsOf(Name);
        public bool CanRemove => SteamId is not null;
        public string RemoveLabel => LocalizationService.FormatKey("FriendsCompareLibraryRemove", Name);
    }
}
