using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Services;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;

namespace LauncherLess.Desktop;

// The friends of the desktop window: the list is created with the window, read once the library is up and asked for news only
// while the window (or Console) is on screen. It shows in the panel at the right, which opens collapsed on every start: a column
// of pictures with a dot for the state. Its button or a pull on its edge opens the whole list, with a card for each friend.
public partial class MainWindow
{
    private const double DesktopFriendsCollapsedWidth = 60, DesktopFriendsExpandedWidth = 300, DesktopFriendsDragThreshold = 24;
    private bool _desktopFriendsExpanded;
    private double _desktopFriendsDragStartX;
    private bool _desktopFriendsDragStartExpanded;
    private FriendEntry? _friendDetail;

    private void InitializeFriends()
    {
        _viewModel.InitializeFriends(_steamApi);
        IsVisibleChanged += (_, _) => UpdateFriendsActivity();
        StateChanged += (_, _) => UpdateFriendsActivity();
        SetDesktopFriendsExpanded(false);
    }

    private async Task StartFriendsAsync(CancellationToken ct)
    {
        await _viewModel.Friends.StartAsync(ct);
        UpdateFriendsActivity();
    }

    internal void UpdateFriendsActivity()
    {
        if (_viewModel?.Friends is not { } friends) return;
        var desktopShown = IsVisible && WindowState != WindowState.Minimized;
        var consoleShown = _controllerWindow is { IsVisible: true } console && console.WindowState != WindowState.Minimized;
        friends.SetActive(desktopShown || consoleShown);
    }

    // ---- collapsed and expanded ----

    private void SetDesktopFriendsExpanded(bool expanded)
    {
        _desktopFriendsExpanded = expanded;
        DesktopFriendsColumn.Width = new GridLength(expanded ? DesktopFriendsExpandedWidth : DesktopFriendsCollapsedWidth);
        DesktopFriendsCollapsed.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        DesktopFriendsExpanded.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        FriendDetailPopup.IsOpen = false;
    }

    private void DesktopFriendsToggle_Click(object sender, RoutedEventArgs e)
    {
        SetDesktopFriendsExpanded(!_desktopFriendsExpanded);
        if (_desktopFriendsExpanded) DesktopFriendsSearchInput.Focus();
        else DesktopFriendsExpandButton.Focus();
    }

    // Like the sidebar at the left, a short pull on the edge switches the panel between its two widths: to the left opens it.
    private void DesktopFriendsResize_DragStarted(object sender, DragStartedEventArgs e)
    {
        _desktopFriendsDragStartX = Mouse.GetPosition(this).X;
        _desktopFriendsDragStartExpanded = _desktopFriendsExpanded;
    }

    private void DesktopFriendsResize_DragDelta(object sender, DragDeltaEventArgs e)
    {
        var pull = _desktopFriendsDragStartX - Mouse.GetPosition(this).X;
        var expand = DesktopFriendsDragExpands(_desktopFriendsDragStartExpanded, pull);
        if (expand != _desktopFriendsExpanded) SetDesktopFriendsExpanded(expand);
    }

    internal static bool DesktopFriendsDragExpands(bool startExpanded, double pullToLeft) =>
        startExpanded ? pullToLeft > -DesktopFriendsDragThreshold : pullToLeft >= DesktopFriendsDragThreshold;

    private void DesktopFriendsRefresh_Click(object sender, RoutedEventArgs e) => _ = _viewModel.Friends.RefreshAsync();

    private void DesktopFriendsSettings_Click(object sender, RoutedEventArgs e) => OpenFriendsSettings();

    private void OpenFriendsSettings()
    {
        FriendDetailPopup.IsOpen = false;
        _viewModel.NavigateCommand.Execute(3);
    }

    // ---- search ----

    private void DesktopFriendsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var search = DesktopFriendsSearchInput.Text;
        DesktopFriendsSearchPlaceholder.Visibility = search.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Predicate<object>? filter = string.IsNullOrWhiteSpace(search) ? null : item => item is FriendEntry friend && friend.Matches(search);
        foreach (var list in new[] { _viewModel.Friends.PlayingFriends, _viewModel.Friends.OnlineFriends, _viewModel.Friends.OfflineFriends })
            CollectionViewSource.GetDefaultView(list).Filter = filter;
    }

    // ---- a friend's card ----

    private void DesktopFriendRow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FriendEntry friend } row) return;
        if (FriendDetailPopup.IsOpen && ReferenceEquals(_friendDetail, friend)) { FriendDetailPopup.IsOpen = false; return; }
        ShowFriendDetail(friend, row);
    }

    private void ShowFriendDetail(FriendEntry friend, FrameworkElement anchor)
    {
        _friendDetail = friend;
        FriendDetailContent.DataContext = friend;
        RefreshFriendDetailButtons();
        FriendDetailPopup.PlacementTarget = anchor;
        FriendDetailPopup.IsOpen = true;
    }

    private void RefreshFriendDetailButtons()
    {
        if (_friendDetail is not { } friend) return;
        FriendDetailNicknameButton.Content = LocalizationService.TranslateKey(friend.HasNickname ? "FriendsChangeNickname" : "FriendsSetNickname");
        FriendDetailFavoriteButton.Content = LocalizationService.TranslateKey(friend.IsFavorite ? "FriendsRemoveFavorite" : "FriendsAddFavorite");
        FriendDetailJoinButton.IsEnabled = _viewModel.Friends.TotalCount > 1;
        if (friend.LinkedGameId is { } gameId && _viewModel.FindLibraryGame(gameId) is { } game)
            FriendDetailGameButton.Content = new TextBlock { Text = LocalizationService.FormatKey("FriendsOpenGame", game.Title), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 290 };
    }

    private void FriendDetailPopup_Closed(object? sender, EventArgs e) => _friendDetail = null;

    private void FriendDetailOpenGame_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail?.LinkedGameId is { } id) OpenFriendGame(id);
    }

    private void OpenFriendGame(long gameId)
    {
        FriendDetailPopup.IsOpen = false;
        if (_viewModel.FindLibraryGame(gameId) is { } game) _viewModel.SelectLibraryGameCommand.Execute(game);
    }

    private void FriendDetailChat_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FriendAccountEntry { ChatUri: { } chat } }) OpenFriendAddress(chat);
    }

    private void FriendDetailProfile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FriendAccountEntry { ProfileUri: { } profile } }) OpenFriendAddress(profile);
    }

    private void OpenFriendAddress(Uri address)
    {
        // only the platforms' web pages and Steam's own client
        if (address.Scheme != Uri.UriSchemeHttps && address.Scheme != "steam") return;
        try { Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        { _viewModel.SetStatusMessage(LocalizationService.TranslateKey("FriendsOpenFailed")); }
    }

    private async void FriendDetailSeparate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FriendAccountEntry account }) return;
        FriendDetailPopup.IsOpen = false;
        await RunFriendChangeAsync(() => _viewModel.Friends.SeparateAsync(account.AccountId));
    }

    private async void FriendDetailNickname_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is not { } friend) return;
        FriendDetailPopup.IsOpen = false;
        await EditFriendNicknameAsync(friend);
    }

    private async Task EditFriendNicknameAsync(FriendEntry friend)
    {
        var nickname = DialogService.PromptText(this, LocalizationService.FormatKey("FriendsNicknamePrompt", friend.PrimaryName),
            LocalizationService.TranslateKey("FriendsNicknameCaption"), friend.Nickname ?? "", 40);
        if (nickname is null) return;
        await RunFriendChangeAsync(() => _viewModel.Friends.SetNicknameAsync(friend.PersonId, nickname));
    }

    private async void FriendDetailFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is not { } friend) return;
        await RunFriendChangeAsync(() => _viewModel.Friends.SetFavoriteAsync(friend.PersonId, !friend.IsFavorite));
        RefreshFriendDetailButtons();
    }

    private void FriendDetailJoin_Click(object sender, RoutedEventArgs e)
    {
        if (_friendDetail is not { } friend || sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        AddFriendJoinItems(menu.Items, friend);
        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private void AddFriendJoinItems(ItemCollection items, FriendEntry friend)
    {
        foreach (var other in _viewModel.Friends.Friends.Where(other => other.PersonId != friend.PersonId)
            .OrderBy(other => other.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var target = other;
            var item = new MenuItem { Header = other.Name + "  ·  " + string.Join(", ", other.Providers.Select(Services.Friends.FriendProviders.DisplayName)) };
            item.Click += async (_, _) =>
            {
                FriendDetailPopup.IsOpen = false;
                await RunFriendChangeAsync(() => _viewModel.Friends.MergeAsync(friend.PersonId, target.PersonId));
            };
            items.Add(item);
        }
    }

    // ---- the menu of a friend ----

    private void DesktopFriendRow_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: FriendEntry friend } row || row.ContextMenu is not { } menu) { e.Handled = true; return; }
        menu.Items.Clear();
        menu.Items.Add(FriendMenuItem(friend.HasNickname ? "FriendsChangeNickname" : "FriendsSetNickname", () => _ = EditFriendNicknameAsync(friend)));
        if (friend.HasNickname)
            menu.Items.Add(FriendMenuItem("FriendsRemoveNickname", () => _ = RunFriendChangeAsync(() => _viewModel.Friends.SetNicknameAsync(friend.PersonId, null))));
        menu.Items.Add(FriendMenuItem(friend.IsFavorite ? "FriendsRemoveFavorite" : "FriendsAddFavorite",
            () => _ = RunFriendChangeAsync(() => _viewModel.Friends.SetFavoriteAsync(friend.PersonId, !friend.IsFavorite))));
        if (friend.LinkedGameId is { } gameId && _viewModel.FindLibraryGame(gameId) is { } game)
        {
            var open = new MenuItem { Header = LocalizationService.FormatKey("FriendsOpenGame", game.Title) };
            open.Click += (_, _) => OpenFriendGame(gameId);
            menu.Items.Add(open);
        }
        menu.Items.Add(new Separator());
        foreach (var account in friend.Accounts)
        {
            if (account.ChatUri is { } chat)
            {
                var item = new MenuItem { Header = LocalizationService.FormatKey("FriendsOpenChatOn", account.ProviderName) };
                item.Click += (_, _) => OpenFriendAddress(chat);
                menu.Items.Add(item);
            }
            if (account.ProfileUri is { } profile)
            {
                var item = new MenuItem { Header = LocalizationService.FormatKey("FriendsOpenProfile", account.ProviderName) };
                item.Click += (_, _) => OpenFriendAddress(profile);
                menu.Items.Add(item);
            }
        }
        if (_viewModel.Friends.TotalCount > 1)
        {
            menu.Items.Add(new Separator());
            var join = new MenuItem { Header = LocalizationService.TranslateKey("FriendsJoinWith") };
            AddFriendJoinItems(join.Items, friend);
            menu.Items.Add(join);
        }
        if (friend.HasSeveralAccounts)
            foreach (var account in friend.Accounts)
            {
                var separate = new MenuItem { Header = LocalizationService.FormatKey("FriendsSeparate", account.ProviderName) };
                separate.Click += async (_, _) => await RunFriendChangeAsync(() => _viewModel.Friends.SeparateAsync(account.AccountId));
                menu.Items.Add(separate);
            }
    }

    private static MenuItem FriendMenuItem(string key, Action action)
    {
        var item = new MenuItem { Header = LocalizationService.TranslateKey(key) };
        item.Click += (_, _) => action();
        return item;
    }

    private async Task RunFriendChangeAsync(Func<Task> change)
    {
        try { await change(); }
        catch (Exception error) when (error is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        { _viewModel.SetStatusMessage(LocalizationService.TranslateKey("FriendsChangeFailed")); }
    }
}
