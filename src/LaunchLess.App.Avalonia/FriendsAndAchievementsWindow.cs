using System.Globalization;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using LaunchLess.Core.Services.Achievements;
using LaunchLess.Core.Services.Friends;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.App.Avalonia;

[SupportedOSPlatform("linux")]
public sealed class FriendsAndAchievementsWindow : Window
{
    private sealed record FriendRowModel(FriendEntry? LiveEntry, StoredFriendPerson? StoredPerson, string DisplayName, string SecondaryText, FriendAvailability Availability, bool IsFavorite, IReadOnlyList<string> Providers, string? AvatarPath)
    {
        public long PersonId => LiveEntry?.PersonId ?? StoredPerson?.Id ?? 0;
        public bool HasSeveralAccounts => (LiveEntry?.Accounts.Count ?? StoredPerson?.Accounts.Count ?? 0) > 1;
    }

    private sealed record AchievementGameRow(
        Game Game,
        GameCopy? PrimaryCopy,
        string Provider,
        int Unlocked,
        int Total,
        double Percent);

    private readonly LibraryStore _store;
    private readonly AvaloniaCoreServices? _coreServices;
    private readonly ResolvedAppearancePalette _palette;
    private readonly CancellationTokenSource _lifetime = new();

    // Friends UI
    private readonly TextBlock _friendsSummaryText;
    private readonly WrapPanel _providerPillsHost = new() { ItemSpacing = 6, LineSpacing = 6 };
    private readonly TextBox _friendsSearchBox;
    private readonly ComboBox _friendsFilterBox;
    private readonly ListBox _friendsList;
    private readonly Button _favoriteBtn;
    private readonly Button _nicknameBtn;
    private readonly Button _hideBtn;
    private readonly Button _mergeBtn;
    private readonly Button _separateBtn;
    private readonly Button _compareSteamBtn;
    private readonly Button _restoreHiddenBtn;
    private readonly TextBlock _playtimeHeader;
    private readonly ListBox _playtimeHistoryList;
    private readonly Button _loadPlaytimeBtn;
    private CancellationTokenSource? _playtimeCts;

    // Achievements UI
    private readonly TextBlock _raritySummaryText;
    private readonly WrapPanel _achProviderPillsHost = new() { ItemSpacing = 6, LineSpacing = 6 };
    private readonly ComboBox _achProviderFilterBox;
    private readonly ComboBox _achStateFilterBox;
    private readonly TextBox _achSearchBox;
    private readonly ProgressBar _achSyncProgress;
    private readonly ListBox _achGamesList;
    private readonly ListBox _achDetailList;
    private readonly TextBlock _achDetailHeader;

    private readonly TextBlock _status;

    private List<FriendRowModel> _allFriendRows = [];
    private List<AchievementGameRow> _allAchievementGames = [];
    private List<GameAchievement> _selectedGameAchievements = [];
    private readonly Dictionary<string, Bitmap?> _bitmapCache = new(StringComparer.Ordinal);
    private bool _busy;
    private bool _closed;

    public FriendsAndAchievementsWindow(LibraryStore store, AvaloniaCoreServices? coreServices = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _coreServices = coreServices;
        _palette = AvaloniaAppearanceService.Current;

        Title = "Friends & Achievements";
        Width = 1040;
        Height = 700;
        MinWidth = 760;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AvaloniaAppearanceService.ApplyToWindow(this, _palette);

        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1B1F27");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");

        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = mutedBrush, VerticalAlignment = VerticalAlignment.Center };

        // ---- Friends Tab Controls ----
        _friendsSummaryText = new TextBlock { FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = textBrush, TextWrapping = TextWrapping.Wrap };
        _friendsSearchBox = new TextBox { PlaceholderText = "Search friends by name or nickname…", MinWidth = 220 };
        _friendsSearchBox.TextChanged += (_, _) => ApplyFriendsFilter();

        _friendsFilterBox = new ComboBox
        {
            ItemsSource = new[] { "All", "In-Game", "Online", "Away / Busy", "Offline", "Favorites" },
            SelectedIndex = 0,
            MinWidth = 135
        };
        _friendsFilterBox.SelectionChanged += (_, _) => ApplyFriendsFilter();

        var refreshFriendsBtn = new Button { Content = "Refresh" };
        refreshFriendsBtn.Click += async (_, _) => await RefreshFriendsLiveAsync();

        var steamChatBtn = new Button { Content = "Open Steam Chat", Classes = { "accent" } };
        steamChatBtn.Click += async (_, _) => await OpenSteamChatAsync();

        var steamSignInBtn = new Button { Content = "Sign in to Steam" };
        steamSignInBtn.Click += async (_, _) => await SignInSteamAsync();

        _restoreHiddenBtn = new Button { Content = "Restore Hidden" };
        _restoreHiddenBtn.Click += async (_, _) => await RunSafeAsync(async () =>
        {
            if (_coreServices is not null) await _coreServices.Friends.RestoreHiddenAsync(_lifetime.Token);
            else await _store.RestoreHiddenFriendsAsync(_lifetime.Token);
            _status.Text = "Restored hidden friends.";
            await ReloadFriendsAsync();
        });

        _friendsList = new ListBox
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };
        _friendsList.SelectionChanged += (_, _) =>
        {
            UpdateFriendActionButtons();
            _ = LoadSelectedFriendPlaytimeHistoryAsync();
        };

        _favoriteBtn = new Button { Content = "★ Favorite", IsEnabled = false };
        _favoriteBtn.Click += async (_, _) => await ToggleFavoriteSelectedAsync();

        _nicknameBtn = new Button { Content = "Nickname…", IsEnabled = false };
        _nicknameBtn.Click += async (_, _) => await EditNicknameSelectedAsync();

        _hideBtn = new Button { Content = "Hide", IsEnabled = false };
        _hideBtn.Click += async (_, _) => await HideSelectedFriendAsync();

        _mergeBtn = new Button { Content = "Merge…", IsEnabled = false };
        _mergeBtn.Click += async (_, _) => await MergeSelectedFriendAsync();

        _separateBtn = new Button { Content = "Separate", IsEnabled = false };
        _separateBtn.Click += async (_, _) => await SeparateSelectedFriendAsync();

        _compareSteamBtn = new Button { Content = "Compare Steam Library…", Classes = { "accent" } };
        _compareSteamBtn.Click += async (_, _) => await OpenSteamComparisonAsync();

        _playtimeHeader = new TextBlock
        {
            Text = "Select a friend to view Steam playtime history for games in your library.",
            FontSize = 12,
            Foreground = mutedBrush,
            TextWrapping = TextWrapping.Wrap
        };
        _playtimeHistoryList = new ListBox
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };
        _loadPlaytimeBtn = new Button { Content = "Refresh Playtime", IsEnabled = false };
        _loadPlaytimeBtn.Click += async (_, _) => await LoadSelectedFriendPlaytimeHistoryAsync();

        var friendsGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto"),
            RowSpacing = 10,
            Margin = new Thickness(12)
        };

        var friendsHeader = new DockPanel();
        var friendsHeaderBtns = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        friendsHeaderBtns.Children.Add(steamChatBtn);
        friendsHeaderBtns.Children.Add(refreshFriendsBtn);
        friendsHeaderBtns.Children.Add(steamSignInBtn);
        DockPanel.SetDock(friendsHeaderBtns, Dock.Right);
        friendsHeader.Children.Add(friendsHeaderBtns);
        friendsHeader.Children.Add(_friendsSummaryText);
        Grid.SetRow(friendsHeader, 0);
        friendsGrid.Children.Add(friendsHeader);

        Grid.SetRow(_providerPillsHost, 1);
        friendsGrid.Children.Add(_providerPillsHost);

        var friendsFilterRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        friendsFilterRow.Children.Add(_friendsSearchBox);
        friendsFilterRow.Children.Add(_friendsFilterBox);
        friendsFilterRow.Children.Add(_restoreHiddenBtn);
        Grid.SetRow(friendsFilterRow, 2);
        friendsGrid.Children.Add(friendsFilterRow);

        var friendsSplit = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,310"),
            ColumnSpacing = 12
        };
        Grid.SetColumn(_friendsList, 0);
        friendsSplit.Children.Add(_friendsList);

        var playtimePanel = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            RowSpacing = 6
        };
        var playtimeTitleRow = new DockPanel();
        DockPanel.SetDock(_loadPlaytimeBtn, Dock.Right);
        playtimeTitleRow.Children.Add(_loadPlaytimeBtn);
        playtimeTitleRow.Children.Add(new TextBlock
        {
            Text = "Friend Playtime History",
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetRow(playtimeTitleRow, 0);
        Grid.SetRow(_playtimeHeader, 1);
        Grid.SetRow(_playtimeHistoryList, 2);
        playtimePanel.Children.Add(playtimeTitleRow);
        playtimePanel.Children.Add(_playtimeHeader);
        playtimePanel.Children.Add(_playtimeHistoryList);
        Grid.SetColumn(playtimePanel, 1);
        friendsSplit.Children.Add(playtimePanel);

        Grid.SetRow(friendsSplit, 3);
        friendsGrid.Children.Add(friendsSplit);

        var friendActionsRow = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        friendActionsRow.Children.Add(_compareSteamBtn);
        friendActionsRow.Children.Add(_favoriteBtn);
        friendActionsRow.Children.Add(_nicknameBtn);
        friendActionsRow.Children.Add(_hideBtn);
        friendActionsRow.Children.Add(_mergeBtn);
        friendActionsRow.Children.Add(_separateBtn);
        Grid.SetRow(friendActionsRow, 4);
        friendsGrid.Children.Add(friendActionsRow);

        var friendsTab = new TabItem
        {
            Header = "Friends",
            Content = friendsGrid
        };

        // ---- Achievements Tab Controls ----
        _raritySummaryText = new TextBlock { FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = textBrush, TextWrapping = TextWrapping.Wrap };
        _achProviderFilterBox = new ComboBox
        {
            ItemsSource = new[] { "All Providers", "Steam", "Epic", "GOG", "RetroAchievements" },
            SelectedIndex = 0,
            MinWidth = 155
        };
        _achProviderFilterBox.SelectionChanged += (_, _) => ApplyAchievementsFilter();

        _achStateFilterBox = new ComboBox
        {
            ItemsSource = new[] { "All", "Unlocked", "Locked" },
            SelectedIndex = 0,
            MinWidth = 115
        };
        _achStateFilterBox.SelectionChanged += (_, _) => ApplyAchievementDetailsFilter();

        _achSearchBox = new TextBox { PlaceholderText = "Search games or achievements…", MinWidth = 210 };
        _achSearchBox.TextChanged += (_, _) =>
        {
            ApplyAchievementsFilter();
            ApplyAchievementDetailsFilter();
        };

        _achSyncProgress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 6, IsVisible = false };

        var syncSelectedBtn = new Button { Content = "Sync Selected Game" };
        syncSelectedBtn.Click += async (_, _) => await SyncSelectedGameAchievementsAsync();

        var syncAllAchBtn = new Button { Content = "Sync All Games", Classes = { "accent" } };
        syncAllAchBtn.Click += async (_, _) => await SyncAllAchievementsAsync();

        var refreshAchBtn = new Button { Content = "Refresh" };
        refreshAchBtn.Click += async (_, _) => await ReloadAchievementsAsync();

        _achGamesList = new ListBox
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };
        _achGamesList.SelectionChanged += async (_, _) => await LoadSelectedGameAchievementsAsync();

        _achDetailHeader = new TextBlock
        {
            Text = "Select a game to inspect individual achievements, icons, and global rarity.",
            Foreground = mutedBrush,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };

        _achDetailList = new ListBox
        {
            Background = surfaceBrush,
            BorderBrush = lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8)
        };

        var achGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*"),
            RowSpacing = 8,
            Margin = new Thickness(12)
        };

        Grid.SetRow(_raritySummaryText, 0);
        achGrid.Children.Add(_raritySummaryText);

        Grid.SetRow(_achProviderPillsHost, 1);
        achGrid.Children.Add(_achProviderPillsHost);

        var achToolbar = new WrapPanel { ItemSpacing = 8, LineSpacing = 6 };
        achToolbar.Children.Add(_achProviderFilterBox);
        achToolbar.Children.Add(_achStateFilterBox);
        achToolbar.Children.Add(_achSearchBox);
        achToolbar.Children.Add(syncSelectedBtn);
        achToolbar.Children.Add(syncAllAchBtn);
        achToolbar.Children.Add(refreshAchBtn);
        Grid.SetRow(achToolbar, 2);
        achGrid.Children.Add(achToolbar);

        Grid.SetRow(_achSyncProgress, 3);
        achGrid.Children.Add(_achSyncProgress);

        var achSplit = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("340,*"),
            ColumnSpacing = 12
        };
        Grid.SetColumn(_achGamesList, 0);
        achSplit.Children.Add(_achGamesList);

        var detailPanel = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            RowSpacing = 6
        };
        Grid.SetRow(_achDetailHeader, 0);
        Grid.SetRow(_achDetailList, 1);
        detailPanel.Children.Add(_achDetailHeader);
        detailPanel.Children.Add(_achDetailList);
        Grid.SetColumn(detailPanel, 1);
        achSplit.Children.Add(detailPanel);

        Grid.SetRow(achSplit, 4);
        achGrid.Children.Add(achSplit);

        var achievementsTab = new TabItem
        {
            Header = "Achievements",
            Content = achGrid
        };

        var tabs = new TabControl { ItemsSource = new[] { friendsTab, achievementsTab } };
        var closeBtn = new Button { Content = "Close", IsCancel = true };
        closeBtn.Click += (_, _) => Close();

        var footer = new DockPanel();
        DockPanel.SetDock(closeBtn, Dock.Right);
        footer.Children.Add(closeBtn);
        footer.Children.Add(_status);

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            RowSpacing = 10,
            Margin = new Thickness(16)
        };
        Grid.SetRow(tabs, 0);
        Grid.SetRow(footer, 1);
        root.Children.Add(tabs);
        root.Children.Add(footer);
        Content = root;

        if (_coreServices is not null)
            _coreServices.Friends.Changed += OnCoreFriendsChanged;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _coreServices?.Friends.SetActive(true);
        await ReloadFriendsAsync();
        await ReloadAchievementsAsync();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        if (_coreServices is not null)
        {
            _coreServices.Friends.Changed -= OnCoreFriendsChanged;
            _coreServices.Friends.SetActive(false);
        }
        try { _playtimeCts?.Cancel(); } catch { }
        _playtimeCts?.Dispose();
        try { _lifetime.Cancel(); } catch { }
        _lifetime.Dispose();
        foreach (var bmp in _bitmapCache.Values)
            bmp?.Dispose();
        _bitmapCache.Clear();
        base.OnClosed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { Close(); e.Handled = true; return; }
        base.OnKeyDown(e);
    }

    private void OnCoreFriendsChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closed)
                RebuildFriendsFromLiveService();
        });
    }

    #region Friends Logic & Rendering

    private async Task ReloadFriendsAsync()
    {
        if (_coreServices is not null)
        {
            if (!_coreServices.Friends.IsStarted)
                await _coreServices.Friends.StartAsync(_lifetime.Token);
            RebuildFriendsFromLiveService();
            return;
        }

        // Fallback mode when constructed with only LibraryStore
        var steamId = await _store.GetPreferenceAsync("steam.id");
        var people = await _store.GetFriendPeopleAsync();
        _friendsSummaryText.Text = string.IsNullOrWhiteSpace(steamId)
            ? $"{people.Count} cached friend(s) · Steam not linked yet"
            : $"{people.Count} cached friend(s) · SteamID64: {steamId}";

        _providerPillsHost.Children.Clear();
        _providerPillsHost.Children.Add(CreateProviderPill("Steam", string.IsNullOrWhiteSpace(steamId) ? "Not connected" : "Connected", !string.IsNullOrWhiteSpace(steamId)));

        _allFriendRows = people
            .Where(p => !p.IsHidden)
            .Select(p =>
            {
                var name = !string.IsNullOrWhiteSpace(p.Nickname)
                    ? p.Nickname
                    : p.Accounts.FirstOrDefault()?.DisplayName ?? $"Friend #{p.Id}";
                var providers = p.Accounts.Select(a => a.Provider).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var avatarPath = p.Accounts.Select(a => a.AvatarPath).FirstOrDefault(path => !string.IsNullOrWhiteSpace(path));
                return new FriendRowModel(null, p, name, string.Join(" · ", providers), FriendAvailability.Offline, p.IsFavorite, providers, avatarPath);
            })
            .OrderByDescending(r => r.IsFavorite)
            .ThenBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        _restoreHiddenBtn.IsEnabled = people.Any(p => p.IsHidden);
        ApplyFriendsFilter();
    }

    private void RebuildFriendsFromLiveService()
    {
        if (_coreServices is null) return;
        var friendsSvc = _coreServices.Friends;
        _friendsSummaryText.Text = $"{friendsSvc.SummaryText} · {friendsSvc.PlayingCount} in-game · {friendsSvc.OnlineCount} online · {friendsSvc.OfflineCount} offline";

        _providerPillsHost.Children.Clear();
        foreach (var p in friendsSvc.Providers)
        {
            if (p.State == FriendListState.NotConnected
                && p.Provider is not (CoreFriendProviders.Steam or CoreFriendProviders.Epic or CoreFriendProviders.Gog or CoreFriendProviders.Xbox)
                && !p.Provider.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
                continue;
            _providerPillsHost.Children.Add(CreateProviderPill(p.Provider, $"{p.Name}: {p.StateText}", p.IsConnected && !p.HasProblem));
        }

        _allFriendRows = friendsSvc.Friends
            .OrderByDescending(f => (int)f.Availability)
            .ThenByDescending(f => f.IsFavorite)
            .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(f => new FriendRowModel(
                f,
                null,
                f.Name,
                string.IsNullOrWhiteSpace(f.OtherNames) ? f.ActivityText : $"{f.OtherNames} · {f.ActivityText}",
                f.Availability,
                f.IsFavorite,
                f.Providers,
                f.AvatarPath))
            .ToList();

        _restoreHiddenBtn.IsEnabled = friendsSvc.HasHiddenFriends;
        ApplyFriendsFilter();
    }

    private void ApplyFriendsFilter()
    {
        var query = _friendsSearchBox.Text?.Trim() ?? "";
        var filter = _friendsFilterBox.SelectedItem as string ?? "All";

        var filtered = _allFriendRows.Where(r =>
        {
            if (!string.IsNullOrWhiteSpace(query))
            {
                var matches = r.LiveEntry?.Matches(query)
                    ?? (r.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                        || r.SecondaryText.Contains(query, StringComparison.CurrentCultureIgnoreCase));
                if (!matches) return false;
            }

            return filter switch
            {
                "In-Game" => r.Availability == FriendAvailability.Playing,
                "Online" => r.Availability >= FriendAvailability.Online,
                "Away / Busy" => r.Availability is FriendAvailability.Away or FriendAvailability.Busy,
                "Offline" => r.Availability <= FriendAvailability.Offline,
                "Favorites" => r.IsFavorite,
                _ => true
            };
        }).ToList();

        var items = new List<ListBoxItem>(Math.Max(1, filtered.Count));
        if (filtered.Count == 0)
        {
            items.Add(new ListBoxItem
            {
                Content = new TextBlock
                {
                    Text = "No friends match this filter. Connect Steam/Epic/GOG or a friends plugin and click Refresh.",
                    Foreground = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2"),
                    Margin = new Thickness(8)
                },
                IsEnabled = false
            });
        }
        else
        {
            foreach (var row in filtered)
                items.Add(new ListBoxItem { Content = BuildFriendRowControl(row), Tag = row });
        }

        _friendsList.ItemsSource = items;
        UpdateFriendActionButtons();
    }

    private Control BuildFriendRowControl(FriendRowModel row)
    {
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");
        var accentBrush = AvaloniaAppearanceService.Brush(_palette, "AccentBrush", "#3B82F6");

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 10,
            Margin = new Thickness(4, 3)
        };

        var avatar = CreateAvatarControl(row.AvatarPath, FriendEntry.InitialsOf(row.DisplayName), row.Availability);
        Grid.SetColumn(avatar, 0);
        grid.Children.Add(avatar);

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        nameRow.Children.Add(new TextBlock
        {
            Text = row.IsFavorite ? $"★ {row.DisplayName}" : row.DisplayName,
            FontWeight = FontWeight.SemiBold,
            Foreground = textBrush
        });
        foreach (var provider in row.Providers)
        {
            nameRow.Children.Add(new Border
            {
                Background = AvaloniaAppearanceService.Brush(_palette, "CanvasBrush", "#14161A"),
                BorderBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                Child = new TextBlock { Text = CoreFriendProviders.DisplayName(provider), FontSize = 10, Foreground = mutedBrush }
            });
        }

        var details = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                nameRow,
                new TextBlock
                {
                    Text = row.SecondaryText,
                    FontSize = 12,
                    Foreground = row.Availability == FriendAvailability.Playing ? accentBrush : mutedBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            }
        };
        Grid.SetColumn(details, 1);
        grid.Children.Add(details);

        var statusLabel = new TextBlock
        {
            Text = FormatAvailability(row.Availability),
            FontSize = 11,
            Foreground = AvailabilityBrush(row.Availability),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(statusLabel, 2);
        grid.Children.Add(statusLabel);

        return grid;
    }

    private FriendRowModel? SelectedFriend => (_friendsList.SelectedItem as ListBoxItem)?.Tag as FriendRowModel;

    private void UpdateFriendActionButtons()
    {
        var selected = SelectedFriend;
        var hasSelection = selected is not null && selected.PersonId > 0;
        _favoriteBtn.IsEnabled = hasSelection;
        _favoriteBtn.Content = selected?.IsFavorite == true ? "☆ Unfavorite" : "★ Favorite";
        _nicknameBtn.IsEnabled = hasSelection;
        _hideBtn.IsEnabled = hasSelection;
        _mergeBtn.IsEnabled = hasSelection && _allFriendRows.Count >= 2;
        _separateBtn.IsEnabled = hasSelection && selected!.HasSeveralAccounts;
        _loadPlaytimeBtn.IsEnabled = TryGetSelectedFriendSteamId(selected) is not null;
    }

    private static string? TryGetSelectedFriendSteamId(FriendRowModel? row)
    {
        if (row is null) return null;
        var liveSteam = row.LiveEntry?.Accounts
            .FirstOrDefault(a => a.Provider.Equals(CoreFriendProviders.Steam, StringComparison.OrdinalIgnoreCase))?.ExternalId;
        if (CoreSteamCredentialStore.IsValidSteamId64(liveSteam)) return liveSteam;
        var storedSteam = row.StoredPerson?.Accounts
            .FirstOrDefault(a => a.Provider.Equals(CoreFriendProviders.Steam, StringComparison.OrdinalIgnoreCase))?.ExternalId;
        return CoreSteamCredentialStore.IsValidSteamId64(storedSteam) ? storedSteam : null;
    }

    private async Task OpenSteamComparisonAsync()
    {
        var selected = SelectedFriend;
        var steamId = TryGetSelectedFriendSteamId(selected);
        var dialog = new SteamLibraryComparisonWindow(_store, _coreServices, steamId, selected?.DisplayName);
        await dialog.ShowDialog(this);
    }

    private async Task LoadSelectedFriendPlaytimeHistoryAsync()
    {
        try { _playtimeCts?.Cancel(); } catch { }
        _playtimeCts?.Dispose();
        _playtimeCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _playtimeCts.Token;

        var selected = SelectedFriend;
        if (selected is null)
        {
            _playtimeHeader.Text = "Select a friend to view Steam playtime history for games in your library.";
            _playtimeHistoryList.ItemsSource = Array.Empty<string>();
            return;
        }

        var steamId = TryGetSelectedFriendSteamId(selected);
        if (steamId is null)
        {
            _playtimeHeader.Text = $"{selected.DisplayName}: No linked Steam account for playtime history.";
            _playtimeHistoryList.ItemsSource = Array.Empty<string>();
            return;
        }

        if (_coreServices is null)
        {
            _playtimeHeader.Text = $"{selected.DisplayName} ({steamId}): Connect Steam with Core services to load playtime history.";
            _playtimeHistoryList.ItemsSource = Array.Empty<string>();
            return;
        }

        _playtimeHeader.Text = $"Loading {selected.DisplayName}'s playtime for your library games…";
        try
        {
            var webSession = await _coreServices.SteamCredentials.GetWebSessionAsync(ct);
            var apiKey = await _coreServices.SteamCredentials.GetApiKeyAsync(ct);
            if (string.IsNullOrWhiteSpace(webSession?.AuthorizationToken) && string.IsNullOrWhiteSpace(apiKey))
            {
                _playtimeHeader.Text = "Connect Steam to view friend playtime history.";
                _playtimeHistoryList.ItemsSource = Array.Empty<string>();
                return;
            }

            var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId, ct);
            var appTitles = new Dictionary<uint, (string Title, double OwnHours)>();
            foreach (var game in games)
            {
                foreach (var copy in game.SourceCopies)
                {
                    if (!copy.IsRetired && copy.Store.Equals("Steam", StringComparison.OrdinalIgnoreCase)
                        && uint.TryParse(copy.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out var appId) && appId > 0)
                    {
                        appTitles.TryAdd(appId, (game.Title, Math.Max(game.PlaytimeSeconds, copy.PlaytimeSeconds) / 3600d));
                    }
                }
            }

            if (appTitles.Count == 0)
            {
                _playtimeHeader.Text = "No Steam games in your local library to compare playtime against.";
                _playtimeHistoryList.ItemsSource = Array.Empty<string>();
                return;
            }

            var minutesByApp = await _coreServices.SteamWebApi.GetFriendPlaytimeAsync(
                webSession?.AuthorizationToken, apiKey, steamId, appTitles.Keys.ToArray(), ct);
            if (ct.IsCancellationRequested || _closed) return;

            var entries = minutesByApp
                .Where(kv => kv.Value > 0 && appTitles.ContainsKey(kv.Key))
                .OrderByDescending(kv => kv.Value)
                .Select(kv =>
                {
                    var (title, ownHours) = appTitles[kv.Key];
                    var friendHours = kv.Value / 60d;
                    return $"{title} — {friendHours:0.#} h (You: {ownHours:0.#} h)";
                })
                .ToList();

            var activityPrefix = selected.Availability == FriendAvailability.Playing && !string.IsNullOrWhiteSpace(selected.SecondaryText)
                ? $"Currently: {selected.SecondaryText} · "
                : "";

            if (entries.Count == 0)
            {
                _playtimeHeader.Text = $"{activityPrefix}No public Steam playtime found for {selected.DisplayName} on games in your library.";
                _playtimeHistoryList.ItemsSource = Array.Empty<string>();
            }
            else
            {
                var totalHours = minutesByApp.Values.Sum() / 60d;
                _playtimeHeader.Text = $"{activityPrefix}{selected.DisplayName}: {entries.Count} shared played game(s) · {totalHours:0.#} h total";
                _playtimeHistoryList.ItemsSource = entries;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed)
                _playtimeHeader.Text = $"Could not load playtime history: {ex.Message}";
        }
    }

    private async Task RefreshFriendsLiveAsync()
    {
        await RunSafeAsync(async () =>
        {
            if (_coreServices is null)
            {
                await ReloadFriendsAsync();
                _status.Text = "Reloaded cached friends.";
                return;
            }
            _status.Text = "Refreshing friends and live presence across connected providers…";
            await _coreServices.Friends.RefreshAsync(lists: true, _lifetime.Token);
            await _coreServices.Friends.DownloadPendingAvatarsAsync(tidy: false, _lifetime.Token);
            RebuildFriendsFromLiveService();
            _status.Text = $"Friends refreshed ({_coreServices.Friends.OnlineCount} online / {_coreServices.Friends.TotalCount} total).";
        });
    }

    private async Task OpenSteamChatAsync()
    {
        if (_coreServices is null)
        {
            _status.Text = "Embedded Steam Chat requires the Linux Core services host.";
            return;
        }
        var friendName = SelectedFriend is { } sel
            && (sel.LiveEntry?.Accounts.Any(a => string.Equals(a.Provider, "Steam", StringComparison.OrdinalIgnoreCase)) == true
                || sel.StoredPerson?.Accounts.Any(a => string.Equals(a.Provider, "Steam", StringComparison.OrdinalIgnoreCase)) == true)
            ? sel.DisplayName
            : null;
        var chatWindow = EmbeddedBrowserWindow.CreateSteamChat(_coreServices, friendName);
        await chatWindow.ShowDialog(this);
        if (chatWindow.CapturedSession)
        {
            _coreServices.Friends.ResetProviderForReconnect("Steam");
            await RefreshFriendsLiveAsync();
        }
    }

    private async Task SignInSteamAsync()
    {
        if (_coreServices is not null)
        {
            var loginWindow = EmbeddedBrowserWindow.CreateStorefrontLogin(_coreServices, "Steam");
            await loginWindow.ShowDialog(this);
            if (loginWindow.CapturedSession)
            {
                _coreServices.Friends.ResetProviderForReconnect("Steam");
                _status.Text = "Steam web session captured.";
                await RefreshFriendsLiveAsync();
            }
            return;
        }

        await RunSafeAsync(async () =>
        {
            _status.Text = "Opening Steam OpenID login in your browser (listening on 127.0.0.1)…";
            var listener = new LinuxLoopbackOAuthListener();
            var steamId = await listener.AuthenticateSteamOpenIdAsync(_lifetime.Token);
            if (string.IsNullOrWhiteSpace(steamId))
            {
                _status.Text = "Steam sign-in was cancelled or timed out.";
                return;
            }
            await _store.SetPreferenceAsync("steam.id", steamId);
            await _store.SetPreferenceAsync("steam.libraryAuth.method", "openid");
            _status.Text = $"Connected Steam account {steamId}.";
            await ReloadFriendsAsync();
        });
    }

    private async Task ToggleFavoriteSelectedAsync()
    {
        if (SelectedFriend is not { PersonId: > 0 } row) return;
        await RunSafeAsync(async () =>
        {
            var next = !row.IsFavorite;
            if (_coreServices is not null) await _coreServices.Friends.SetFavoriteAsync(row.PersonId, next, _lifetime.Token);
            else await _store.SetFriendFavoriteAsync(row.PersonId, next, _lifetime.Token);
            _status.Text = next ? $"Pinned {row.DisplayName} to favorites." : $"Removed {row.DisplayName} from favorites.";
            await ReloadFriendsAsync();
        });
    }

    private async Task EditNicknameSelectedAsync()
    {
        if (SelectedFriend is not { PersonId: > 0 } row) return;
        var current = row.LiveEntry?.Nickname ?? row.StoredPerson?.Nickname ?? "";
        var updated = await ShowThemedTextPromptAsync(
            "Friend Nickname",
            $"Enter a custom nickname for {row.DisplayName} (leave blank to clear):",
            current);
        if (updated is null) return;

        await RunSafeAsync(async () =>
        {
            if (_coreServices is not null) await _coreServices.Friends.SetNicknameAsync(row.PersonId, updated, _lifetime.Token);
            else await _store.SetFriendNicknameAsync(row.PersonId, string.IsNullOrWhiteSpace(updated) ? null : updated.Trim(), _lifetime.Token);
            _status.Text = string.IsNullOrWhiteSpace(updated)
                ? $"Cleared nickname for {row.DisplayName}."
                : $"Updated nickname to '{updated.Trim()}'.";
            await ReloadFriendsAsync();
        });
    }

    private async Task HideSelectedFriendAsync()
    {
        if (SelectedFriend is not { PersonId: > 0 } row) return;
        await RunSafeAsync(async () =>
        {
            if (_coreServices is not null) await _coreServices.Friends.HideAsync(row.PersonId, _lifetime.Token);
            else await _store.HideFriendAsync(row.PersonId, _lifetime.Token);
            _status.Text = $"Hidden {row.DisplayName}. Click 'Restore Hidden' to bring hidden friends back.";
            await ReloadFriendsAsync();
        });
    }

    private async Task MergeSelectedFriendAsync()
    {
        if (SelectedFriend is not { PersonId: > 0 } target) return;
        var candidates = _allFriendRows.Where(r => r.PersonId > 0 && r.PersonId != target.PersonId).ToArray();
        if (candidates.Length == 0) return;

        var chosen = await ShowThemedChoiceDialogAsync(
            "Merge Friend Accounts",
            $"Choose another friend entry to merge into '{target.DisplayName}':",
            candidates,
            c => $"{c.DisplayName} ({string.Join(", ", c.Providers)})");
        if (chosen is null) return;

        await RunSafeAsync(async () =>
        {
            if (_coreServices is not null) await _coreServices.Friends.MergeAsync(target.PersonId, chosen.PersonId, _lifetime.Token);
            else await _store.MergeFriendPeopleAsync(target.PersonId, chosen.PersonId, _lifetime.Token);
            _status.Text = $"Merged '{chosen.DisplayName}' into '{target.DisplayName}'.";
            await ReloadFriendsAsync();
        });
    }

    private async Task SeparateSelectedFriendAsync()
    {
        if (SelectedFriend is not { PersonId: > 0, HasSeveralAccounts: true } row) return;
        var accounts = row.LiveEntry is not null
            ? row.LiveEntry.Accounts.Select(a => (AccountId: a.AccountId, Label: $"{a.ProviderName}: {a.DisplayName}")).ToArray()
            : (row.StoredPerson?.Accounts ?? []).Select(a => (AccountId: a.Id, Label: $"{a.Provider}: {a.DisplayName}")).ToArray();
        if (accounts.Length < 2) return;

        var chosen = await ShowThemedChoiceDialogAsync(
            "Separate Linked Account",
            $"Select which platform account to split out from '{row.DisplayName}':",
            accounts,
            a => a.Label);
        if (chosen.AccountId == 0) return;

        await RunSafeAsync(async () =>
        {
            if (_coreServices is not null) await _coreServices.Friends.SeparateAsync(chosen.AccountId, _lifetime.Token);
            else await _store.SeparateFriendAccountAsync(chosen.AccountId, _lifetime.Token);
            _status.Text = $"Separated {chosen.Label} into its own friend entry.";
            await ReloadFriendsAsync();
        });
    }

    #endregion

    #region Achievements Logic & Rendering

    private async Task ReloadAchievementsAsync()
    {
        var games = await _store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
        var summaries = await _store.GetAchievementCardSummariesAsync();

        var rows = new List<AchievementGameRow>();
        var totalUnlocked = 0;
        var totalAchievements = 0;
        var completedGames = 0;
        var providerCounts = new Dictionary<string, (int Unlocked, int Total, int Games)>(StringComparer.OrdinalIgnoreCase);

        foreach (var game in games)
        {
            GameCopy? bestCopy = null;
            (int Unlocked, int Total, double Percent) bestSummary = (0, 0, -1d);
            foreach (var c in game.SourceCopies)
            {
                if (c.IsRetired || c.Id <= 0) continue;
                if (!summaries.TryGetValue(c.Id, out var s) || s.Total <= 0) continue;
                var normPct = Math.Clamp(s.Percent >= 0 ? s.Percent : 100d * s.Unlocked / s.Total, 0d, 100d);
                if (bestCopy is null || normPct > bestSummary.Percent || (Math.Abs(normPct - bestSummary.Percent) < 0.001 && s.Total > bestSummary.Total))
                {
                    bestCopy = c;
                    bestSummary = (s.Unlocked, s.Total, normPct);
                }
            }

            var copy = bestCopy
                ?? game.SourceCopies.FirstOrDefault(c => !c.IsRetired && CoreAchievementProviders.SupportsStoreAchievements(c.Store))
                ?? game.SourceCopies.FirstOrDefault(c => !c.IsRetired);
            var provider = copy?.Store ?? "Steam";

            if (bestCopy is not null && bestSummary.Total > 0)
            {
                totalUnlocked += bestSummary.Unlocked;
                totalAchievements += bestSummary.Total;
                if (bestSummary.Unlocked >= bestSummary.Total) completedGames++;

                providerCounts.TryGetValue(provider, out var pc);
                providerCounts[provider] = (pc.Unlocked + bestSummary.Unlocked, pc.Total + bestSummary.Total, pc.Games + 1);
                rows.Add(new AchievementGameRow(game, copy, provider, bestSummary.Unlocked, bestSummary.Total, bestSummary.Percent));
            }
            else if (copy is not null && (CoreAchievementProviders.SupportsStoreAchievements(copy.Store) || string.Equals(copy.Store, "Emulador", StringComparison.OrdinalIgnoreCase)))
            {
                rows.Add(new AchievementGameRow(game, copy, provider, 0, 0, 0));
            }
        }

        _allAchievementGames = rows
            .OrderByDescending(r => r.Total > 0)
            .ThenByDescending(r => r.Percent)
            .ThenBy(r => r.Game.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var pct = totalAchievements > 0 ? totalUnlocked * 100d / totalAchievements : 0d;
        _raritySummaryText.Text = totalAchievements == 0
            ? "No synced achievements yet. Click 'Sync All Games' to fetch Steam, Epic, GOG, and RetroAchievements."
            : $"Total unlocked: {totalUnlocked:N0}/{totalAchievements:N0} ({pct:0.0}%) · 🏆 {completedGames} completed game(s)";

        _achProviderPillsHost.Children.Clear();
        foreach (var (prov, stats) in providerCounts.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            _achProviderPillsHost.Children.Add(CreateProviderPill(prov, $"{prov}: {stats.Unlocked}/{stats.Total} ({stats.Games} games)", active: true));
        }

        // Update provider filter list dynamically if plugins or other providers exist
        var providers = new List<string> { "All Providers", "Steam", "Epic", "GOG", "RetroAchievements" };
        foreach (var p in _allAchievementGames.Select(g => g.Provider).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!providers.Contains(p, StringComparer.OrdinalIgnoreCase))
                providers.Add(p);
        }
        var currentFilter = _achProviderFilterBox.SelectedItem as string ?? "All Providers";
        _achProviderFilterBox.ItemsSource = providers;
        _achProviderFilterBox.SelectedItem = providers.FirstOrDefault(p => p.Equals(currentFilter, StringComparison.OrdinalIgnoreCase)) ?? "All Providers";

        ApplyAchievementsFilter();
    }

    private void ApplyAchievementsFilter()
    {
        var provider = _achProviderFilterBox.SelectedItem as string ?? "All Providers";
        var query = _achSearchBox.Text?.Trim() ?? "";

        var filtered = _allAchievementGames.Where(g =>
        {
            if (!string.Equals(provider, "All Providers", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(g.Provider, provider, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.IsNullOrWhiteSpace(query)
                && !g.Game.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                return false;
            return true;
        }).ToList();

        var items = new List<ListBoxItem>(Math.Max(1, filtered.Count));
        if (filtered.Count == 0)
        {
            items.Add(new ListBoxItem
            {
                Content = new TextBlock
                {
                    Text = "No games match the current filter.",
                    Foreground = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2"),
                    Margin = new Thickness(6)
                },
                IsEnabled = false
            });
        }
        else
        {
            var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
            var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");

            foreach (var row in filtered)
            {
                var badge = row.Total == 0
                    ? "Not synced"
                    : row.Percent >= 100
                        ? $"🏆 {row.Unlocked}/{row.Total} (100%)"
                        : $"{row.Unlocked}/{row.Total} ({row.Percent:0}%)";

                var panel = new StackPanel
                {
                    Spacing = 4,
                    Margin = new Thickness(4, 3),
                    Children =
                    {
                        new TextBlock { Text = row.Game.Title, FontWeight = FontWeight.SemiBold, Foreground = textBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = $"{row.Provider} · {badge}", FontSize = 12, Foreground = mutedBrush },
                        new ProgressBar { Minimum = 0, Maximum = 100, Value = row.Total > 0 ? Math.Clamp(row.Percent, 0, 100) : 0, Height = 4 }
                    }
                };
                items.Add(new ListBoxItem { Content = panel, Tag = row });
            }
        }

        _achGamesList.ItemsSource = items;
    }

    private AchievementGameRow? SelectedAchievementGame => (_achGamesList.SelectedItem as ListBoxItem)?.Tag as AchievementGameRow;

    private async Task LoadSelectedGameAchievementsAsync()
    {
        var row = SelectedAchievementGame;
        if (row?.PrimaryCopy is not { } copy)
        {
            _selectedGameAchievements = [];
            _achDetailHeader.Text = "Select a game to inspect achievements.";
            _achDetailList.ItemsSource = Array.Empty<ListBoxItem>();
            return;
        }

        try
        {
            var view = await _store.GetAchievementViewAsync(copy.Id, _lifetime.Token);
            _selectedGameAchievements = view.Achievements.ToList();

            var ultraRare = _selectedGameAchievements.Count(a => a.IsUnlocked && a.RarityPercent is > 0 and < 5);
            var veryRare = _selectedGameAchievements.Count(a => a.IsUnlocked && a.RarityPercent is >= 5 and < 15);
            var rare = _selectedGameAchievements.Count(a => a.IsUnlocked && a.RarityPercent is >= 15 and < 35);
            var unlocked = _selectedGameAchievements.Count(a => a.IsUnlocked);

            _achDetailHeader.Text = _selectedGameAchievements.Count == 0
                ? $"{row.Game.Title} ({row.Provider}) — No cached achievements yet. Click 'Sync Selected Game'."
                : $"{row.Game.Title} · {unlocked}/{_selectedGameAchievements.Count} unlocked · Rarity: ◆ {ultraRare} Ultra Rare (<5%) · {veryRare} Very Rare · {rare} Rare";

            ApplyAchievementDetailsFilter();
        }
        catch (Exception ex)
        {
            _achDetailHeader.Text = $"Could not load achievements: {ex.Message}";
        }
    }

    private void ApplyAchievementDetailsFilter()
    {
        var stateFilter = _achStateFilterBox.SelectedItem as string ?? "All";
        var query = _achSearchBox.Text?.Trim() ?? "";

        var filtered = _selectedGameAchievements.Where(a =>
        {
            if (stateFilter == "Unlocked" && !a.IsUnlocked) return false;
            if (stateFilter == "Locked" && a.IsUnlocked) return false;
            if (!string.IsNullOrWhiteSpace(query)
                && !a.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                && !a.Description.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                return false;
            return true;
        })
        .OrderByDescending(a => a.IsUnlocked)
        .ThenBy(a => a.RarityPercent ?? 100d)
        .ToList();

        var items = new List<ListBoxItem>(filtered.Count);
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");

        foreach (var ach in filtered)
        {
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 10,
                Margin = new Thickness(4, 4),
                Opacity = ach.IsUnlocked ? 1.0 : 0.72
            };

            var iconPath = _coreServices?.AchievementIcons.GetCachedPath(ach.IconUrl);
            var iconControl = CreateAchievementIconControl(iconPath, ach.IsUnlocked);
            Grid.SetColumn(iconControl, 0);
            grid.Children.Add(iconControl);

            var desc = ach.IsSecret && !ach.IsUnlocked && string.IsNullOrWhiteSpace(ach.Description)
                ? "Hidden achievement"
                : ach.Description;

            var info = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = ach.Name, FontWeight = FontWeight.SemiBold, Foreground = textBrush, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = desc, FontSize = 12, Foreground = mutedBrush, TextWrapping = TextWrapping.Wrap },
                    new TextBlock
                    {
                        Text = string.Join(" · ", new[] { ach.StateLabel, ach.UnlockedAtLabel, ach.MetadataWithoutRarityLabel }.Where(s => !string.IsNullOrWhiteSpace(s))),
                        FontSize = 11,
                        Foreground = mutedBrush
                    }
                }
            };
            Grid.SetColumn(info, 1);
            grid.Children.Add(info);

            if (ach.RarityPercent is >= 0 and <= 100)
            {
                var rarityTier = ach.RarityPercent.Value < 5 ? "◆ Ultra Rare"
                    : ach.RarityPercent.Value < 15 ? "◆ Very Rare"
                    : ach.RarityPercent.Value < 35 ? "Rare"
                    : "Common";
                var rarityBadge = new Border
                {
                    Background = AvaloniaAppearanceService.Brush(_palette, "CanvasBrush", "#14161A"),
                    BorderBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(8, 3),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = $"{ach.RarityPercent.Value:0.#}% · {rarityTier}",
                        FontSize = 11,
                        Foreground = ach.RarityPercent.Value < 15
                            ? AvaloniaAppearanceService.Brush(_palette, "AccentBrush", "#60A5FA")
                            : mutedBrush
                    }
                };
                Grid.SetColumn(rarityBadge, 2);
                grid.Children.Add(rarityBadge);
            }

            items.Add(new ListBoxItem { Content = grid });
        }

        _achDetailList.ItemsSource = items;
    }

    private async Task SyncSelectedGameAchievementsAsync()
    {
        if (_coreServices is null)
        {
            _status.Text = "Achievement sync requires the Linux Core services host.";
            return;
        }
        if (SelectedAchievementGame is not { PrimaryCopy: { } copy } row)
        {
            _status.Text = "Select a game first to sync its achievements.";
            return;
        }

        await RunSafeAsync(async () =>
        {
            _status.Text = $"Syncing achievements for {row.Game.Title}…";
            var summary = await _coreServices.AchievementSync.SyncAsync(copy, _lifetime.Token, forceRefresh: true);
            _status.Text = $"{row.Game.Title}: {summary.Unlocked}/{summary.Definitions} unlocked ({summary.Status}).";
            await ReloadAchievementsAsync();
            await LoadSelectedGameAchievementsAsync();
        });
    }

    private async Task SyncAllAchievementsAsync()
    {
        if (_coreServices is null)
        {
            _status.Text = "Achievement sync requires the Linux Core services host.";
            return;
        }

        await RunSafeAsync(async () =>
        {
            _achSyncProgress.IsVisible = true;
            _achSyncProgress.Value = 0;
            try
            {
                var candidates = await _store.GetAchievementSyncCandidatesAsync(_lifetime.Token);
                var progress = new Progress<AchievementSyncQueueProgress>(p => Dispatcher.UIThread.Post(() =>
                {
                    if (_closed) return;
                    _achSyncProgress.Value = p.Total > 0 ? p.Finished * 100.0 / p.Total : 0;
                    _status.Text = $"Syncing achievements ({p.Finished}/{p.Total}): {p.Item} — {p.Outcome}";
                }));

                var batch = await _coreServices.AchievementSync.SyncAllAsync(candidates, progress, _lifetime.Token, forceRefresh: false);

                var raText = "";
                if (await _coreServices.RetroAchievements.GetSavedAccountAsync(_lifetime.Token) is not null)
                {
                    var mode = await _coreServices.RetroAchievements.GetPreferredModeAsync(_lifetime.Token);
                    var raBatch = await _coreServices.AchievementSync.SyncAllTitlesAsync("RetroAchievements", mode, progress, _lifetime.Token, forceRefresh: false);
                    raText = $" · RetroAchievements: {raBatch.Updated} updated";
                }

                _achSyncProgress.Value = 100;
                _status.Text = $"Achievements synced: {batch.Updated} updated, {batch.Cached} cached, {batch.Failed} failed{raText}.";
                await ReloadAchievementsAsync();
            }
            finally
            {
                if (!_closed) _achSyncProgress.IsVisible = false;
            }
        });
    }

    #endregion

    #region Themed Helpers & Dialogs

    private Border CreateProviderPill(string providerId, string text, bool active)
    {
        var textBrush = AvaloniaAppearanceService.Brush(_palette, "TextBrush", "#F1F5F9");
        var mutedBrush = AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#9AA4B2");
        var surfaceBrush = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1B1F27");
        var lineBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D");
        var accentBrush = AvaloniaAppearanceService.Brush(_palette, "AccentBrush", "#3B82F6");

        return new Border
        {
            Background = surfaceBrush,
            BorderBrush = active ? accentBrush : lineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(10, 4),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    StorefrontIconView.Create(providerId, 14, active ? textBrush : mutedBrush),
                    new TextBlock { Text = text, FontSize = 11, Foreground = active ? textBrush : mutedBrush }
                }
            }
        };
    }

    private Control CreateAvatarControl(string? avatarPath, string initials, FriendAvailability availability)
    {
        var host = new Grid { Width = 38, Height = 38 };
        var bitmap = TryLoadCachedBitmap(avatarPath);
        Control visual = bitmap is not null
            ? new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                ClipToBounds = true,
                Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill }
            }
            : new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Background = AvaloniaAppearanceService.Brush(_palette, "CanvasBrush", "#14161A"),
                BorderBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D"),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = initials,
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

        var dot = new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = AvailabilityBrush(availability),
            Stroke = AvaloniaAppearanceService.Brush(_palette, "SurfaceBrush", "#1B1F27"),
            StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom
        };

        host.Children.Add(visual);
        host.Children.Add(dot);
        return host;
    }

    private Control CreateAchievementIconControl(string? iconPath, bool unlocked)
    {
        var bitmap = TryLoadCachedBitmap(iconPath);
        if (bitmap is not null)
        {
            return new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(6),
                ClipToBounds = true,
                Child = new Image { Source = bitmap, Stretch = Stretch.UniformToFill }
            };
        }

        return new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(6),
            Background = AvaloniaAppearanceService.Brush(_palette, "CanvasBrush", "#14161A"),
            BorderBrush = AvaloniaAppearanceService.Brush(_palette, "LineBrush", "#2B313D"),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = unlocked ? "🏆" : "🔒",
                FontSize = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private Bitmap? TryLoadCachedBitmap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        if (_bitmapCache.TryGetValue(path, out var existing)) return existing;
        try
        {
            var bmp = new Bitmap(path);
            _bitmapCache[path] = bmp;
            return bmp;
        }
        catch
        {
            _bitmapCache[path] = null;
            return null;
        }
    }

    private IBrush AvailabilityBrush(FriendAvailability availability) => availability switch
    {
        FriendAvailability.Playing => new SolidColorBrush(Color.Parse("#4ADE80")),
        FriendAvailability.Online => new SolidColorBrush(Color.Parse("#38BDF8")),
        FriendAvailability.Busy => new SolidColorBrush(Color.Parse("#F87171")),
        FriendAvailability.Away => new SolidColorBrush(Color.Parse("#FBBF24")),
        _ => AvaloniaAppearanceService.Brush(_palette, "MutedBrush", "#64748B")
    };

    private static string FormatAvailability(FriendAvailability availability) => availability switch
    {
        FriendAvailability.Playing => "In-Game",
        FriendAvailability.Online => "Online",
        FriendAvailability.Busy => "Busy",
        FriendAvailability.Away => "Away",
        FriendAvailability.Offline => "Offline",
        _ => "Unknown"
    };

    private async Task<string?> ShowThemedTextPromptAsync(string title, string prompt, string initialValue)
    {
        string? result = null;
        var input = new TextBox { Text = initialValue, MinWidth = 320 };
        var ok = new Button { Content = "Save", Classes = { "accent" }, IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            Width = 440,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap },
                    input,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, ok }
                    }
                }
            }
        };
        AvaloniaAppearanceService.ApplyToWindow(dialog, _palette);

        ok.Click += (_, _) => { result = input.Text ?? ""; dialog.Close(); };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => { input.Focus(); input.SelectAll(); };

        await dialog.ShowDialog(this);
        return result;
    }

    private async Task<T?> ShowThemedChoiceDialogAsync<T>(string title, string prompt, IReadOnlyList<T> items, Func<T, string> labelOf)
    {
        T? selected = default;
        var list = new ListBox
        {
            Height = 220,
            ItemsSource = items.Select(item => new ListBoxItem { Content = labelOf(item), Tag = item }).ToArray()
        };
        var ok = new Button { Content = "Confirm", Classes = { "accent" }, IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true };

        var dialog = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap },
                    list,
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, ok }
                    }
                }
            }
        };
        AvaloniaAppearanceService.ApplyToWindow(dialog, _palette);

        ok.Click += (_, _) =>
        {
            if (list.SelectedItem is ListBoxItem { Tag: T chosen })
                selected = chosen;
            dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        dialog.Opened += (_, _) => { if (items.Count > 0) list.SelectedIndex = 0; list.Focus(); };

        await dialog.ShowDialog(this);
        return selected;
    }

    private async Task RunSafeAsync(Func<Task> action)
    {
        if (_busy || _closed) return;
        _busy = true;
        try { await action(); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AppDiagnosticsLog.Warning("FriendsAndAchievementsWindow", ex.Message, ex);
            _status.Text = ex.Message;
        }
        finally { _busy = false; }
    }

    #endregion
}
