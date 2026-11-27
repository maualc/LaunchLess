using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Friends;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace LauncherLess.Desktop;

// Friends: the unified list of the connected platforms, as a tile of Home's rail. Resting on it shows who is playing and online
// under the rail; its page shows every friend in cards (playing, online, offline), and a friend's card opens what can be done
// with them: see the game they play, give them a nickname, mark them as a favourite. The list keeps itself up to date while
// Console is on screen.
public sealed partial class ControllerWindow
{
    private const string FriendsScreen = "Amigos";
    private const string FriendsSearchTag = "friends-search";
    private const string FriendsFilterTag = "friends-filter";
    private const string FriendsSteamChatTag = "friends-steam-chat";
    private const string FriendsRefreshTag = "friends-refresh";
    private const string FriendNicknameKeyboardTag = "friend-nickname-keyboard";
    private const int FriendsPanelCards = 4;
    private TextBlock? _friendsTileBadge;
    private string _friendsPageSignature = "";
    private string _friendsSearch = "";
    private string? _friendsProvider;
    private Button? _friendsSearchButton;
    private readonly HashSet<string> _collapsedFriendsSections = new(StringComparer.Ordinal);
    private readonly List<(Button Header, List<Button> FirstRow)> _friendsSections = [];
    private FriendEntry? _friendNicknameTarget;
    private string _friendNickname = "";
    private TextBox? _friendNicknameBox;

    private FriendsService? Friends => _vm.Friends;

    private Game? FindFriendGame(long id) => _games.FirstOrDefault(game => game.Id == id) ?? _vm.FindLibraryGame(id);

    private void AttachFriends()
    {
        if (Friends is not { } friends) return;
        friends.Changed += FriendsChanged;
        Closed += (_, _) => friends.Changed -= FriendsChanged;
    }

    private void FriendsChanged(object? sender, EventArgs e)
    {
        if (_closed) return;
        UpdateFriendsTileBadge();
        if (_homeTilePanelKind == HomeTileKind.Friends) RefreshHomeTilePanel();
        if (_screen == FriendsScreen && _detail is null && _modal is null && FriendsPageSignature() != _friendsPageSignature)
            Render();
    }

    // ---- the tile and the panel under the rail ----

    private void AddFriendsTileBadge(Grid surface, double size)
    {
        _friendsTileBadge = new TextBlock { FontSize = 13, FontWeight = FontWeights.Bold, Foreground = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var badge = new Border
        {
            MinWidth = 26, Height = 26, CornerRadius = new CornerRadius(13), Padding = new Thickness(7, 0, 7, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 8, 8, 0),
            Background = FriendAvailabilityBrushConverter.Playing, Child = _friendsTileBadge, IsHitTestVisible = false
        };
        surface.Children.Add(badge);
        UpdateFriendsTileBadge();
    }

    private void UpdateFriendsTileBadge()
    {
        if (_friendsTileBadge?.Parent is not Border badge) return;
        var online = Friends?.OnlineCount ?? 0;
        _friendsTileBadge.Text = online.ToString(CultureInfo.CurrentCulture);
        badge.Visibility = online > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private HomeTileContent BuildFriendsTileContent()
    {
        var friends = Friends;
        if (friends is null || friends.TotalCount == 0)
            return new HomeTileContent(LocalizationService.TranslateKey("FriendsHeadlineNone"), LocalizationService.TranslateKey("FriendsAboutConnect"), [], []);
        var playing = friends.PlayingFriends;
        var headline = playing.Count switch
        {
            0 when friends.OnlineCount == 0 => LocalizationService.TranslateKey("FriendsHeadlineNobody"),
            0 => friends.OnlineCount == 1 ? LocalizationService.TranslateKey("FriendsHeadlineOneOnline") : LocalizationService.FormatKey("FriendsHeadlineOnline", friends.OnlineCount),
            1 => LocalizationService.TranslateKey("FriendsHeadlineOnePlaying"),
            _ => LocalizationService.FormatKey("FriendsHeadlinePlaying", playing.Count)
        };
        var about = playing.Count > 0
            ? string.Join(" · ", playing.Take(3).Select(friend => LocalizationService.FormatKey("FriendsAboutPlays", friend.Name, friend.GameTitle ?? "")))
              + (playing.Count > 3 ? " …" : "")
            : LocalizationService.TranslateKey("FriendsAboutQuiet");
        about += " " + LocalizationService.TranslateKey("FriendsAboutDown");
        var stats = new List<(string Value, string Label)>
        {
            (playing.Count.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("FriendsStatPlaying")),
            (friends.OnlineCount.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("FriendsStatOnline")),
            (friends.TotalCount.ToString("N0", CultureInfo.CurrentCulture), LocalizationService.TranslateKey("FriendsStatTotal"))
        };
        // the ones playing or online first; with nobody online, the favourites and the last seen
        var shown = friends.Friends.Where(friend => friend.IsOnline).Take(FriendsPanelCards).ToList();
        if (shown.Count == 0) shown = friends.Friends.Take(FriendsPanelCards).ToList();
        var cards = shown.Select(friend => new HomeTileCardSpec(friend.Name, friend.ActivityText, "Amigos", () => FriendCardImage(friend),
            () => OpenFriendsPage(friend), Friend: friend)).ToArray();
        return new HomeTileContent(headline, about, stats, cards);
    }

    // The picture of a friend's card: the art of the library game they play, or none (their blurred picture fills it then).
    private ImageSource? FriendCardImage(FriendEntry friend) =>
        friend.LinkedGameId is { } id && FindFriendGame(id) is { } game ? GameTileImage(game) : null;

    // What a friend's card adds over the picture: their profile picture with the state, and the marks of their platforms.
    private void DecorateFriendCard(Grid surface, Image image, FriendEntry friend, double height)
    {
        if (image.Source is null && friend.AvatarPath is { } path && LoadLocalBitmap(path, 160) is { } blurred)
        {
            surface.Children.Insert(1, new Image
            {
                Source = blurred, Stretch = Stretch.UniformToFill, Opacity = .45, IsHitTestVisible = false,
                Effect = new BlurEffect { Radius = 28, RenderingBias = RenderingBias.Performance }
            });
        }
        var size = Math.Clamp(height * .4, 48, 96);
        var avatar = FriendAvatarElement(friend, size);
        avatar.HorizontalAlignment = HorizontalAlignment.Left;
        avatar.VerticalAlignment = VerticalAlignment.Top;
        avatar.Margin = new Thickness(14, 14, 0, 0);
        surface.Children.Insert(surface.Children.Count - 1, avatar);
        var marks = FriendProviderMarks(friend, 28, Brushes.White);
        marks.HorizontalAlignment = HorizontalAlignment.Right;
        marks.VerticalAlignment = VerticalAlignment.Top;
        marks.Margin = new Thickness(0, 14, 14, 0);
        surface.Children.Add(marks);
    }

    private static FrameworkElement FriendAvatarElement(FriendEntry friend, double size)
    {
        var grid = new Grid { Width = size, Height = size, IsHitTestVisible = false };
        var back = new Ellipse { StrokeThickness = 2, Stroke = new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)) };
        back.SetResourceReference(Shape.FillProperty, "RaisedBrush");
        grid.Children.Add(back);
        var initials = new TextBlock
        {
            Text = friend.Initials, FontSize = size * .36, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        initials.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        grid.Children.Add(initials);
        if (friend.AvatarPath is { } path && LoadLocalBitmap(path, (int)Math.Ceiling(size * 2)) is { } picture)
            grid.Children.Add(new Ellipse { Fill = new ImageBrush(picture) { Stretch = Stretch.UniformToFill }, Margin = new Thickness(2) });
        if (friend.IsOnline)
        {
            var dot = size * .26;
            grid.Children.Add(new Ellipse
            {
                Width = dot, Height = dot, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Fill = FriendAvailabilityBrushConverter.For(friend.Availability), Stroke = Brushes.Black, StrokeThickness = Math.Max(2, dot * .16)
            });
        }
        if (!friend.IsOnline) grid.Opacity = .7;
        return grid;
    }

    private static StackPanel FriendProviderMarks(FriendEntry friend, double size, Brush fill)
    {
        var marks = new StackPanel { Orientation = Orientation.Horizontal, IsHitTestVisible = false };
        foreach (var provider in friend.Providers)
        {
            if (StoreLogos.Create(provider, size, fill) is { } mark)
            {
                mark.Margin = new Thickness(8, 0, 0, 0);
                mark.Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 0, Opacity = .7 };
                marks.Children.Add(mark);
            }
        }
        return marks;
    }

    // ---- a game's page: who is playing it right now ----

    private FrameworkElement? FriendsPlayingLine(Game game)
    {
        if (Friends?.PlayingIn(game.Id) is not { Count: > 0 } playing) return null;
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var friend in playing.Take(5))
        {
            var avatar = FriendAvatarElement(friend, 34);
            avatar.Margin = new Thickness(0, 0, 6, 0);
            line.Children.Add(avatar);
        }
        var text = playing.Count == 1
            ? LocalizationService.FormatKey("FriendsPlayingThisOne", playing[0].Name)
            : LocalizationService.FormatKey("FriendsPlayingThisMany", playing[0].Name, playing.Count - 1);
        line.Children.Add(new TextBlock
        {
            Text = text, FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center,
            Foreground = FriendAvailabilityBrushConverter.Playing, Margin = new Thickness(4, 0, 0, 0)
        });
        AutomationProperties.SetName(line, text);
        return line;
    }

    // ---- the page ----

    private void OpenFriendsPage(FriendEntry? friend)
    {
        CancelSteamTrailerPreview(stopAnyTrailer: true);
        _focusedHomeTile = HomeTileKind.Friends;
        _friendsSearch = "";
        _friendsProvider = null;
        _homePageFocusTag = friend is null ? null : FriendTag(friend);
        Go(FriendsScreen);
    }

    private static string FriendTag(FriendEntry friend) => "friend:" + friend.PersonId.ToString(CultureInfo.InvariantCulture);

    private string FriendsPageSignature() => Friends is not { } friends ? "" : string.Join("|", friends.Friends.Select(friend =>
        $"{friend.PersonId}:{friend.Name}:{friend.OtherNames}:{friend.Availability}:{friend.ActivityText}:{friend.AvatarPath}:{friend.IsFavorite}:{string.Join(',', friend.Providers)}"))
        + "#" + string.Join(",", friends.Providers.Where(status => status.HasProblem).Select(status => status.Provider + status.StateText));

    private void OpenFriendsSearch() => OpenConsoleSearch(FilterSearchOptions("FriendsSearch", "FriendsSearch", _friendsSearch, query =>
    {
        _friendsSearch = query.Trim();
        _homePageFocusTag = FriendsSearchTag;
        Render();
    }));

    private void ShowFriendsStoreFilter(FrameworkElement? anchor)
    {
        var panel = new StackPanel();
        panel.Children.Add(RawText(LocalizationService.TranslateKey("FriendsStoreFilter"), 28));
        Button? selectedOption = null;

        void AddOption(string? provider, string label, FrameworkElement icon)
        {
            var selected = provider == _friendsProvider;
            var option = RawButton(label, () =>
            {
                Dismiss();
                if (selected) return;
                _friendsProvider = provider;
                _homePageFocusTag = FriendsFilterTag;
                Render();
            });
            ConsoleComponents.StyleActionRow(option, UsesModernConsolePresentation);
            option.Tag = "friends-store:" + (provider ?? "all");
            option.MinHeight = 52;
            option.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var caption = RawText(label, 20);
            caption.Margin = new Thickness(0);
            option.Content = ConsoleComponents.CreateRowContent(icon, caption, selected ? ControllerIcons.Create("Siguiendo", 18) : null);
            AutomationProperties.SetName(option, label);
            if (selected)
            {
                selectedOption = option;
                AutomationProperties.SetItemStatus(option, LocalizationService.TranslateKey("FriendsStoreSelected"));
            }
            panel.Children.Add(option);
        }

        AddOption(null, LocalizationService.TranslateKey("FriendsAllStores"), ControllerIcons.Create("Tiendas"));
        var providers = Friends?.Friends.SelectMany(friend => friend.Providers).ToHashSet(StringComparer.Ordinal);
        foreach (var provider in FriendProviders.All)
        {
            if (provider == _friendsProvider || providers?.Contains(provider) == true)
                AddOption(provider, FriendProviders.DisplayName(provider), StoreLogos.Create(provider, 24, Brushes.White) ?? ControllerIcons.Create("Tiendas"));
        }
        ShowSelectorPopup(panel, anchor, selectedOption);
    }

    private void RenderFriendsPage()
    {
        var friends = Friends;
        _friendsPageSignature = FriendsPageSignature();
        ShowHomePageBackground(null);
        var pageWidth = Math.Max(640, (_bodyScroll.ViewportWidth > 0 ? _bodyScroll.ViewportWidth : Width - 80) - FocusOutlineClearance * 2);
        var column = new StackPanel { Margin = new Thickness(36, 6, 36, 24), HorizontalAlignment = HorizontalAlignment.Left, Width = pageWidth - 72 };

        var header = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titles = new StackPanel();
        titles.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("FriendsTitle"), FontSize = 40, FontWeight = FontWeights.SemiBold });
        titles.Children.Add(new TextBlock { Text = friends?.SummaryText ?? "", FontSize = 19, Opacity = .8, Margin = new Thickness(0, 2, 0, 0) });
        var activeFilters = new[] { _friendsSearch.Length > 0 ? LocalizationService.FormatKey("FriendsSearchResults", _friendsSearch) : null,
            _friendsProvider is { } provider ? FriendProviders.DisplayName(provider) : null };
        if (activeFilters.Any(label => label is not null))
            titles.Children.Add(new TextBlock { Text = string.Join(" · ", activeFilters.OfType<string>()), FontSize = 17,
                Opacity = .8, Margin = new Thickness(0, 6, 12, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        header.Children.Add(titles);

        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        Button AddControl(string icon, string labelKey, string tag, Action action)
        {
            var button = IconButton(icon, action);
            var label = LocalizationService.TranslateKey(labelKey);
            AutomationProperties.SetName(button, label);
            button.ToolTip = label;
            button.Tag = tag;
            button.GotKeyboardFocus += (_, _) => _homePageFocusTag = tag;
            toolbar.Children.Add(button);
            return button;
        }
        var search = _friendsSearchButton = AddControl("Buscar", "FriendsSearch", FriendsSearchTag, OpenFriendsSearch);
        var filter = AddControl("Filtros", "FriendsStoreFilter", FriendsFilterTag,
            () => ShowFriendsStoreFilter(System.Windows.Input.Keyboard.FocusedElement as FrameworkElement));
        var steamChat = AddControl("SteamChat", "GameOverlaySteamChat", FriendsSteamChatTag, OpenConsoleSteamChat);
        var refresh = AddControl("Actualizar", "FriendsRefresh", FriendsRefreshTag, () => { if (Friends is { } list) _ = list.RefreshAsync(); });
        if (friends is not null && refresh.Content is FrameworkElement refreshIcon)
            refreshIcon.SetBinding(LoadingRotation.IsActiveProperty,
                new System.Windows.Data.Binding(nameof(FriendsService.IsRefreshing)) { Source = friends });
        Grid.SetColumn(toolbar, 1);
        header.Children.Add(toolbar);
        column.Children.Add(header);

        foreach (var status in friends?.Providers.Where(status => status.HasProblem) ?? [])
        {
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            if (StoreLogos.Create(status.Provider, 20, Brushes.White) is { } mark) { mark.Margin = new Thickness(0, 2, 10, 0); mark.VerticalAlignment = VerticalAlignment.Top; line.Children.Add(mark); }
            line.Children.Add(new TextBlock { Text = status.StateText, FontSize = 17, Opacity = .78, TextWrapping = TextWrapping.Wrap });
            column.Children.Add(line);
        }

        var cards = new List<Button>();
        _friendsSections.Clear();
        if (friends is null || friends.TotalCount == 0)
        {
            column.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("FriendsEmptyTitle"), FontSize = 28, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 30, 0, 8) });
            column.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("FriendsAboutConnect"), FontSize = 19, Opacity = .8, TextWrapping = TextWrapping.Wrap, MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left });
        }
        else
        {
            var columns = Math.Clamp((int)((pageWidth - 72) / 470), 2, 4);
            var cardWidth = (pageWidth - 72 - columns * 16) / columns;
            foreach (var (key, group) in new[] { ("FriendsSectionPlaying", friends.PlayingFriends), ("FriendsSectionOnline", friends.OnlineFriends), ("FriendsSectionOffline", friends.OfflineFriends) })
            {
                var list = group.Where(friend => friend.Matches(_friendsSearch)
                    && (_friendsProvider is null || friend.Providers.Contains(_friendsProvider))).ToArray();
                if (list.Length == 0) continue;
                var collapsed = _collapsedFriendsSections.Contains(key);
                var label = LocalizationService.TranslateKey(key) + " · " + list.Length.ToString(CultureInfo.CurrentCulture);
                var tag = "friends-section:" + key;
                var section = RawButton(label, () =>
                {
                    if (!_collapsedFriendsSections.Remove(key)) _collapsedFriendsSections.Add(key);
                    _homePageFocusTag = tag;
                    Render();
                });
                section.Tag = tag;
                section.Content = (collapsed ? "▸" : "▾") + "  " + label;
                section.FontSize = 17;
                section.FontWeight = FontWeights.SemiBold;
                section.MinHeight = 42;
                section.Padding = new Thickness(12, 6, 12, 6);
                section.Margin = new Thickness(0, 10, 16, 10);
                section.HorizontalContentAlignment = HorizontalAlignment.Left;
                section.GotKeyboardFocus += (_, _) => _homePageFocusTag = tag;
                AutomationProperties.SetHelpText(section, LocalizationService.TranslateKey(collapsed ? "FriendsSectionExpand" : "FriendsSectionCollapse"));
                column.Children.Add(section);

                var firstRow = new List<Button>();
                _friendsSections.Add((section, firstRow));
                if (collapsed) continue;
                var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
                foreach (var friend in list)
                {
                    var card = CreateFriendPageCard(friend, cardWidth);
                    wrap.Children.Add(card);
                    cards.Add(card);
                    if (firstRow.Count < columns) firstRow.Add(card);
                }
                column.Children.Add(wrap);
            }
            if (_friendsSections.Count == 0)
                column.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("FriendsNoMatches"), FontSize = 23, Margin = new Thickness(0, 30, 0, 8) });
        }
        _body.Children.Add(column);
        ConsoleFontScaling.Apply(column, LibraryTextScale, _accessibilitySettings.BoldText);

        var focusTag = _homePageFocusTag;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != FriendsScreen || _modal is not null || !_body.Children.Contains(column)) return;
            var target = focusTag switch
            {
                FriendsSearchTag => search,
                FriendsFilterTag => filter,
                FriendsSteamChatTag => steamChat,
                FriendsRefreshTag => refresh,
                _ => _friendsSections.Select(section => section.Header).FirstOrDefault(section => Equals(section.Tag, focusTag))
                    ?? cards.FirstOrDefault(card => Equals(card.Tag, focusTag)) ?? cards.FirstOrDefault()
                    ?? _friendsSections.FirstOrDefault().Header ?? search
            };
            target.Focus();
            BringConsoleFocusIntoView(target);
        }));
    }

    private bool HandleFriendsPageDirection(FrameworkElement? focused, ControllerAction action)
    {
        if (_screen != FriendsScreen || _detail is not null || focused is not Button button) return false;
        var sectionIndex = _friendsSections.FindIndex(section => section.Header == button);
        var target = action switch
        {
            ControllerAction.Up when sectionIndex == 0 => _friendsSearchButton,
            ControllerAction.Up => _friendsSections.FirstOrDefault(section => section.FirstRow.Contains(button)).Header,
            ControllerAction.Down when sectionIndex >= 0 => _friendsSections[sectionIndex].FirstRow.FirstOrDefault()
                ?? _friendsSections.Skip(sectionIndex + 1).FirstOrDefault().Header,
            ControllerAction.Down when button.Tag is FriendsSearchTag or FriendsFilterTag or FriendsSteamChatTag or FriendsRefreshTag => _friendsSections.FirstOrDefault().Header,
            _ => null
        };
        if (target is null || !target.Focus()) return false;
        BringConsoleFocusIntoView(target);
        return true;
    }

    private Button CreateFriendPageCard(FriendEntry friend, double width)
    {
        var card = RawButton(friend.Name, () => ShowFriendModal(friend));
        ConsoleComponents.StyleCardButton(card, false);
        card.Tag = FriendTag(friend);
        card.Width = width;
        card.Height = 136;
        card.MinHeight = 0;
        card.Padding = new Thickness(0);
        card.Margin = new Thickness(0, 0, 16, 16);
        card.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        card.VerticalContentAlignment = VerticalAlignment.Stretch;
        AutomationProperties.SetName(card, friend.Name);
        AutomationProperties.SetHelpText(card, friend.ActivityText);
        card.GotKeyboardFocus += (_, _) => _homePageFocusTag = FriendTag(friend);

        var surface = new Grid { Width = width, Height = 136, ClipToBounds = true };
        var back = new Border();
        back.SetResourceReference(Border.BackgroundProperty, "RaisedBrush");
        surface.Children.Add(back);
        if (FriendCardImage(friend) is { } art)
        {
            surface.Children.Add(new Image { Source = art, Stretch = Stretch.UniformToFill, Opacity = .55, IsHitTestVisible = false });
            surface.Children.Add(new Border { IsHitTestVisible = false, Background = new LinearGradientBrush(Color.FromArgb(230, 0, 0, 0), Color.FromArgb(70, 0, 0, 0), 0) });
        }
        var row = new Grid { Margin = new Thickness(18, 14, 18, 14) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var avatar = FriendAvatarElement(friend, 92);
        avatar.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(avatar);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 12, 0) };
        text.Children.Add(new TextBlock { Text = friend.Name + (friend.IsFavorite ? "  ★" : ""), FontSize = 25, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White });
        text.Children.Add(new TextBlock
        {
            Text = friend.ActivityText, FontSize = 18, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0),
            Foreground = friend.IsPlaying ? FriendAvailabilityBrushConverter.Playing : new SolidColorBrush(Color.FromArgb(215, 255, 255, 255))
        });
        if (friend.OtherNames.Length > 0)
            text.Children.Add(new TextBlock { Text = friend.OtherNames, FontSize = 15, Opacity = .6, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        var marks = FriendProviderMarks(friend, 32, Brushes.White);
        marks.VerticalAlignment = VerticalAlignment.Center;
        marks.Margin = new Thickness(4, 0, 0, 0);
        Grid.SetColumn(marks, 2);
        row.Children.Add(marks);
        surface.Children.Add(row);
        card.Content = ConsoleComponents.Raise(surface);
        return card;
    }

    // ---- a friend ----

    private void ShowFriendModal(FriendEntry friend)
    {
        var panel = new StackPanel();
        var top = new Grid { Margin = new Thickness(0, 0, 0, 18) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.Children.Add(FriendAvatarElement(friend, 112));
        var heading = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(22, 0, 0, 0) };
        heading.Children.Add(new TextBlock { Text = friend.Name, FontSize = 34, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        if (friend.OtherNames.Length > 0) heading.Children.Add(new TextBlock { Text = friend.OtherNames, FontSize = 18, Opacity = .7 });
        heading.Children.Add(new TextBlock
        {
            Text = friend.ActivityText, FontSize = 20, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            Foreground = friend.IsPlaying ? FriendAvailabilityBrushConverter.Playing : null
        });
        Grid.SetColumn(heading, 1);
        top.Children.Add(heading);
        panel.Children.Add(top);

        foreach (var account in friend.Accounts)
        {
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            if (StoreLogos.Create(account.Provider, 26, Brushes.White) is { } mark)
            {
                mark.Margin = new Thickness(0, 2, 14, 0);
                mark.VerticalAlignment = VerticalAlignment.Top;
                line.Children.Add(mark);
            }
            var details = new StackPanel();
            details.Children.Add(new TextBlock
            {
                Text = account.DisplayName + "  ·  " + account.ProviderName + (account.Experimental ? " (" + LocalizationService.TranslateKey("FriendsExperimental") + ")" : ""),
                FontSize = 20, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis
            });
            details.Children.Add(new TextBlock { Text = account.ActivityText, FontSize = 17, Opacity = .75, TextWrapping = TextWrapping.Wrap });
            line.Children.Add(details);
            panel.Children.Add(line);
        }

        var actions = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        if (friend.LinkedGameId is { } gameId && FindFriendGame(gameId) is { } game)
        {
            var open = RawButton(LocalizationService.FormatKey("FriendsOpenGame", game.Title), () => { Dismiss(); OpenGameDetails(game); });
            open.Tag = "friend-open-game";
            ConsoleComponents.StylePrimaryButton(open, UsesModernConsolePresentation);
            open.SetResourceReference(ForegroundProperty, "AccentTextBrush");
            actions.Children.Add(open);
        }
        if (friend.Accounts.FirstOrDefault(account => account.Provider == FriendProviders.Steam && account.ChatUri is not null) is { } steamAccount)
        {
            var chat = RawButton(LocalizationService.FormatKey("FriendsOpenChatOn", steamAccount.ProviderName), () => OpenConsoleSteamFriendChat(steamAccount));
            chat.Tag = "friend-steam-chat";
            actions.Children.Add(chat);
        }
        var nickname = RawButton(LocalizationService.TranslateKey(friend.HasNickname ? "FriendsChangeNickname" : "FriendsSetNickname"), () => OpenFriendNicknameKeyboard(friend));
        nickname.Tag = "friend-nickname";
        actions.Children.Add(nickname);
        if (friend.HasNickname)
            actions.Children.Add(RawButton(LocalizationService.TranslateKey("FriendsRemoveNickname"), () => _ = Safe(async () =>
            {
                Dismiss();
                await Friends!.SetNicknameAsync(friend.PersonId, null);
                Render();
            })));
        var favorite = RawButton(LocalizationService.TranslateKey(friend.IsFavorite ? "FriendsRemoveFavorite" : "FriendsAddFavorite"), () => _ = Safe(async () =>
        {
            Dismiss();
            await Friends!.SetFavoriteAsync(friend.PersonId, !friend.IsFavorite);
            Render();
        }));
        favorite.Tag = "friend-favorite";
        actions.Children.Add(favorite);
        panel.Children.Add(actions);
        panel.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("FriendsConsoleJoinHint"), FontSize = 16, Opacity = .6, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) });
        ShowModal(panel, width: 900);
    }

    private void OpenConsoleSteamChat()
    {
        var chatView = new GameOverlaySteamChatView(_vm.GetSteamChatSessionAsync, _vm.GetSteamFriendChatProfileIdsAsync)
        {
            Height = Math.Clamp((ActualHeight > 0 ? ActualHeight : 900) - 220, 420, 740)
        };
        var panel = new Grid();
        panel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var title = RawText(LocalizationService.TranslateKey("GameOverlaySteamChat"), 26);
        title.FontWeight = FontWeights.SemiBold;
        title.Margin = new Thickness(0);
        title.VerticalAlignment = VerticalAlignment.Center;
        var close = Button("Close", Dismiss);
        close.MinHeight = 40;
        close.Margin = new Thickness(0);
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        header.Children.Add(title);
        Grid.SetRow(header, 0);
        panel.Children.Add(header);

        var chatFrame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = chatView
        };
        chatFrame.SetResourceReference(Border.BackgroundProperty, "CanvasBrush");
        chatFrame.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        Grid.SetRow(chatFrame, 1);
        panel.Children.Add(chatFrame);

        panel.Unloaded += (_, _) => chatView.Dispose();
        ShowModal(panel, backRow: false, width: Math.Clamp((ActualWidth > 0 ? ActualWidth : 1280) - 120, 720, 1180));
        _ = chatView.OnNavigatedToAsync();
    }

    private void OpenConsoleSteamFriendChat(FriendAccountEntry steamAccount)
    {
        Dismiss();
        new SteamFriendChatWindow(this, _vm, steamAccount).ShowDialog();
    }

    // ---- the nickname, typed with the keyboard on screen ----

    private void OpenFriendNicknameKeyboard(FriendEntry friend)
    {
        DismissAllModals();
        _friendNicknameTarget = friend;
        _returnFocus = System.Windows.Input.Keyboard.FocusedElement;
        _friendNicknameBox = new TextBox
        {
            IsReadOnly = true, FontSize = 24, MinHeight = 56, Focusable = false, IsTabStop = false, TextWrapping = TextWrapping.NoWrap,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        ConsoleComponents.StyleTextBox(_friendNicknameBox, UsesModernConsolePresentation);
        var title = LocalizationService.FormatKey("FriendsNicknameKeyboardTitle", friend.PrimaryName);
        AutomationProperties.SetName(_friendNicknameBox, title);
        SetFriendNickname(friend.Nickname ?? "");
        var keyboard = new ConsoleVirtualKeyboard
        {
            Width = Math.Min(900, Math.Max(320, ActualWidth - 80)), Margin = new Thickness(0, 0, 0, 58), Tag = FriendNicknameKeyboardTag, Focusable = true
        };
        keyboard.Open(title, LocalizationService.TranslateKey("FriendsNicknameKeyboardSubmit"), PlayStationControllerLabels);
        keyboard.SetField(_friendNicknameBox);
        keyboard.TextEntered += TypeFriendNickname;
        keyboard.BackspaceRequested += EraseFriendNickname;
        keyboard.ClearRequested += () => SetFriendNickname("");
        keyboard.SubmitRequested += SubmitFriendNickname;
        keyboard.DismissRequested += Dismiss;
        keyboard.LayoutChanged += ScheduleAccessibilityAppearance;
        _modal = keyboard;
        _root.Children.Add(keyboard);
        _shell.IsEnabled = false;
        KeyboardNavigation.SetTabNavigation(keyboard, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetDirectionalNavigation(keyboard, KeyboardNavigationMode.Contained);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!_closed && ReferenceEquals(_modal, keyboard)) keyboard.Focus();
        }));
        ScheduleAccessibilityAppearance();
    }

    private void SetFriendNickname(string value)
    {
        _friendNickname = value;
        if (_friendNicknameBox is null) return;
        _friendNicknameBox.Text = value;
        _friendNicknameBox.CaretIndex = value.Length;
    }

    private void TypeFriendNickname(string text)
    {
        var printable = string.Concat(text.Where(character => !char.IsControl(character)));
        if (printable.Length > 0 && _friendNickname.Length + printable.Length <= 40) SetFriendNickname(_friendNickname + printable);
    }

    private void EraseFriendNickname()
    {
        if (_friendNickname.Length > 0) SetFriendNickname(_friendNickname[..^1]);
    }

    private void SubmitFriendNickname()
    {
        if (_friendNicknameTarget is not { } friend) { Dismiss(); return; }
        var nickname = _friendNickname.Trim();
        Dismiss();
        _ = Safe(async () =>
        {
            await Friends!.SetNicknameAsync(friend.PersonId, nickname.Length == 0 ? null : nickname);
            _homePageFocusTag = FriendTag(friend);
            if (_screen == FriendsScreen) Render();
        });
    }

    private bool HandleFriendNicknameKeyboardKey(KeyEventArgs e)
    {
        if (_modal is not ConsoleVirtualKeyboard { Tag: FriendNicknameKeyboardTag } keyboard) return false;
        switch (e.Key)
        {
            case Key.Escape: Dismiss(); e.Handled = true; return true;
            case Key.Back: keyboard.UsePhysicalTyping(); EraseFriendNickname(); e.Handled = true; return true;
            default: return keyboard.HandleNavigationKey(e);
        }
    }
}
