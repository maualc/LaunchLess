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
    private const string FriendNicknameKeyboardTag = "friend-nickname-keyboard";
    private const int FriendsPanelCards = 8;
    private TextBlock? _friendsTileBadge;
    private string _friendsPageSignature = "";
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
        if (_screen == "Inicio" && _detail is null && _homeTilePanelKind == HomeTileKind.Friends) RefreshHomeTilePanel();
        if (_screen == FriendsScreen && _detail is null && _modal is null && FriendsPageSignature() != _friendsPageSignature)
        {
            if (System.Windows.Input.Keyboard.FocusedElement is FrameworkElement { Tag: string tag } && tag.StartsWith("friend:", StringComparison.Ordinal))
                _homePageFocusTag = tag;
            Render();
        }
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
        var marks = FriendProviderMarks(friend, 20, Brushes.White);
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
        _homePageFocusTag = friend is null ? null : FriendTag(friend);
        Go(FriendsScreen);
    }

    private static string FriendTag(FriendEntry friend) => "friend:" + friend.PersonId.ToString(CultureInfo.InvariantCulture);

    private string FriendsPageSignature() => Friends is not { } friends ? "" : string.Join("|", friends.Friends.Select(friend =>
        $"{friend.PersonId}:{friend.Name}:{friend.Availability}:{friend.ActivityText}:{friend.AvatarPath}:{friend.IsFavorite}:{string.Join(',', friend.Providers)}"))
        + "#" + string.Join(",", friends.Providers.Where(status => status.HasProblem).Select(status => status.Provider + status.StateText));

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
        header.Children.Add(titles);
        var refresh = RawButton(LocalizationService.TranslateKey("FriendsRefresh"), () => { if (Friends is { } list) _ = list.RefreshAsync(); });
        refresh.Tag = "friends-refresh";
        refresh.VerticalAlignment = VerticalAlignment.Top;
        Grid.SetColumn(refresh, 1);
        header.Children.Add(refresh);
        column.Children.Add(header);

        foreach (var status in friends?.Providers.Where(status => status.HasProblem) ?? [])
        {
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            if (StoreLogos.Create(status.Provider, 20, Brushes.White) is { } mark) { mark.Margin = new Thickness(0, 2, 10, 0); mark.VerticalAlignment = VerticalAlignment.Top; line.Children.Add(mark); }
            line.Children.Add(new TextBlock { Text = status.StateText, FontSize = 17, Opacity = .78, TextWrapping = TextWrapping.Wrap });
            column.Children.Add(line);
        }

        var cards = new List<Button>();
        if (friends is null || friends.TotalCount == 0)
        {
            column.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("FriendsEmptyTitle"), FontSize = 28, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 30, 0, 8) });
            column.Children.Add(new TextBlock { Text = LocalizationService.TranslateKey("FriendsAboutConnect"), FontSize = 19, Opacity = .8, TextWrapping = TextWrapping.Wrap, MaxWidth = 820, HorizontalAlignment = HorizontalAlignment.Left });
        }
        else
        {
            var columns = Math.Clamp((int)((pageWidth - 72) / 470), 2, 4);
            var cardWidth = (pageWidth - 72 - columns * 16) / columns;
            foreach (var (key, list) in new[] { ("FriendsSectionPlaying", friends.PlayingFriends), ("FriendsSectionOnline", friends.OnlineFriends), ("FriendsSectionOffline", friends.OfflineFriends) })
            {
                if (list.Count == 0) continue;
                column.Children.Add(new TextBlock
                {
                    Text = LocalizationService.TranslateKey(key) + " · " + list.Count.ToString(CultureInfo.CurrentCulture),
                    FontSize = 17, FontWeight = FontWeights.SemiBold, Opacity = .7, Margin = new Thickness(4, 18, 0, 10)
                });
                var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
                foreach (var friend in list)
                {
                    var card = CreateFriendPageCard(friend, cardWidth);
                    wrap.Children.Add(card);
                    cards.Add(card);
                }
                column.Children.Add(wrap);
            }
        }
        _body.Children.Add(column);
        ConsoleFontScaling.Apply(column, LibraryTextScale, _accessibilitySettings.BoldText);

        var focusTag = _homePageFocusTag;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closed || _screen != FriendsScreen || _modal is not null) return;
            var target = cards.FirstOrDefault(card => Equals(card.Tag, focusTag)) ?? cards.FirstOrDefault() ?? (FrameworkElement)refresh;
            target.Focus();
            BringConsoleFocusIntoView(target);
        }));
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
        var row = new Grid { Margin = new Thickness(18, 14, 16, 14) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var avatar = FriendAvatarElement(friend, 92);
        avatar.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(avatar);
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 0, 0) };
        var name = new DockPanel();
        var marks = FriendProviderMarks(friend, 18, Brushes.White);
        DockPanel.SetDock(marks, Dock.Right);
        marks.VerticalAlignment = VerticalAlignment.Center;
        name.Children.Add(marks);
        name.Children.Add(new TextBlock { Text = friend.Name + (friend.IsFavorite ? "  ★" : ""), FontSize = 25, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White });
        text.Children.Add(name);
        text.Children.Add(new TextBlock
        {
            Text = friend.ActivityText, FontSize = 18, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 4, 0, 0),
            Foreground = friend.IsPlaying ? FriendAvailabilityBrushConverter.Playing : new SolidColorBrush(Color.FromArgb(215, 255, 255, 255))
        });
        if (friend.OtherNames.Length > 0)
            text.Children.Add(new TextBlock { Text = friend.OtherNames, FontSize = 15, Opacity = .6, Foreground = Brushes.White, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 3, 0, 0) });
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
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
            case Key.Back: EraseFriendNickname(); e.Handled = true; return true;
            case Key.Enter: SubmitFriendNickname(); e.Handled = true; return true;
            case Key.Up or Key.Down or Key.Left or Key.Right:
                var action = e.Key switch { Key.Up => ControllerAction.Up, Key.Down => ControllerAction.Down, Key.Left => ControllerAction.Left, _ => ControllerAction.Right };
                if (keyboard.HandleAction(action, _input.IsDown(ControllerAction.LeftTrigger), _input.IsDown(ControllerAction.Search))) { e.Handled = true; return true; }
                return false;
            default: return false;
        }
    }
}
