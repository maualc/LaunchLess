using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Friends;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Friends;
using LaunchLess.Desktop.ViewModels;

internal static partial class Program
{
    private static async Task CheckGameOverlayAsync()
    {
        var defaultShortcut = GameOverlayShortcut.Default;
        var customShortcut = new GameOverlayShortcut(ModifierKeys.Control | ModifierKeys.Shift, Key.F8);
        Check(defaultShortcut.DisplayText == "Ctrl + Alt" && GameOverlayShortcut.Parse(null) == defaultShortcut,
            "Existing profiles get the Ctrl+Alt shortcut");
        Check(GameOverlayShortcut.Parse(customShortcut.PreferenceValue) == customShortcut,
            "A customized shortcut survives preference serialization");
        Check(GameOverlayShortcut.Parse("7:L") == defaultShortcut && GameOverlayShortcut.Parse("2:None") == defaultShortcut
            && GameOverlayShortcut.Parse("1:F4") == defaultShortcut,
            "The launcher return shortcut, Alt+F4 and lone modifiers cannot be assigned to the overlay");

        var chord = new GameOverlayChord();
        Check(!chord.Update(false, true, false) && !chord.Update(true, false, false)
            && !chord.Update(false, true, false) && !chord.Update(false, true, false)
            && !chord.Update(false, false, false) && chord.Update(true, false, false)
            && !chord.Update(true, false, false),
            "The overlay ignores held keys and waits until the entire chord is released before switching focus");
        Check(!chord.Update(false, true, false) && !chord.Update(false, false, true)
            && !chord.Update(false, true, false) && !chord.Update(true, false, false),
            "An extended chord cancels the pending modifier-only shortcut until release");

        var overlayVisibility = new GameOverlayVisibility();
        Check(!overlayVisibility.ShouldClose(GameOverlayForeground.Overlay, true, 0)
            && !overlayVisibility.ShouldClose(GameOverlayForeground.None, true, 16)
            && !overlayVisibility.ShouldClose(GameOverlayForeground.Game, true, 32)
            && !overlayVisibility.ShouldClose(GameOverlayForeground.Game, true, 1000),
            "Returning foreground to the game after one frame leaves the overlay open");
        Check(!overlayVisibility.ShouldClose(GameOverlayForeground.Overlay, false, 1016)
            && !overlayVisibility.ShouldClose(GameOverlayForeground.None, false, 1450)
            && !overlayVisibility.ShouldClose(GameOverlayForeground.Overlay, true, 1500),
            "Briefly losing the foreground and game bounds does not dismiss the overlay");
        Check(!overlayVisibility.ShouldClose(GameOverlayForeground.Overlay, false, 1516)
            && overlayVisibility.ShouldClose(GameOverlayForeground.Overlay, false, 2100),
            "A game window that stays unavailable dismisses the overlay after a grace period");
        overlayVisibility.Reset();
        Check(!overlayVisibility.ShouldClose(GameOverlayForeground.Game, true, 2200)
            && overlayVisibility.ShouldClose(GameOverlayForeground.Other, false, 2216),
            "Switching to another application dismisses the overlay immediately");

        var timerState = new GameOverlayTimerState();
        var t0 = new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        Check(timerState.CountdownDuration == TimeSpan.FromMinutes(5)
            && GameOverlayTimerState.FormatCountdown(timerState.GetCountdownRemaining(t0)) == "00:05:00",
            "The overlay timer starts with a five-minute countdown");
        timerState.SetCountdownDuration(TimeSpan.FromSeconds(90));
        timerState.ToggleCountdown(t0);
        Check(timerState.IsCountdownRunning
            && GameOverlayTimerState.FormatCountdown(timerState.GetCountdownRemaining(t0.AddSeconds(10.2))) == "00:01:20",
            "A running countdown tracks remaining time using elapsed wall clock time");
        timerState.ToggleCountdown(t0.AddSeconds(30));
        Check(!timerState.IsCountdownRunning && timerState.GetCountdownRemaining(t0.AddSeconds(50)) == TimeSpan.FromSeconds(60),
            "Pausing the countdown freezes its remaining duration");
        timerState.ToggleCountdown(t0.AddSeconds(50));
        Check(!timerState.Advance(t0.AddSeconds(109))
            && timerState.Advance(t0.AddSeconds(110))
            && !timerState.Advance(t0.AddSeconds(111))
            && !timerState.IsCountdownRunning && timerState.IsCountdownCompleted
            && GameOverlayTimerState.FormatCountdown(timerState.GetCountdownRemaining(t0.AddSeconds(111))) == "00:00:00",
            "Finishing a countdown raises completion once and stops at zero");
        timerState.ResetCountdown();
        Check(!timerState.IsCountdownCompleted && timerState.GetCountdownRemaining(t0.AddSeconds(112)) == TimeSpan.FromSeconds(90),
            "Resetting the countdown restores the configured duration");
        timerState.ToggleStopwatch(t0);
        Check(timerState.IsStopwatchRunning
            && GameOverlayTimerState.FormatElapsed(timerState.GetStopwatchElapsed(t0.AddSeconds(65.8))) == "00:01:05",
            "The stopwatch counts elapsed seconds while running");
        timerState.ToggleStopwatch(t0.AddSeconds(65));
        Check(!timerState.IsStopwatchRunning && timerState.GetStopwatchElapsed(t0.AddSeconds(90)) == TimeSpan.FromSeconds(65),
            "Pausing the stopwatch holds its elapsed duration");
        timerState.ResetStopwatch();
        Check(timerState.GetStopwatchElapsed(t0.AddSeconds(95)) == TimeSpan.Zero,
            "Resetting the stopwatch returns to zero");

        Check(GameOverlaySteamChatView.IsAllowedSteamChatUri("https://steamcommunity.com/chat/")
            && GameOverlaySteamChatView.IsAllowedSteamChatUri("https://steamcommunity.com/chat/invite/abc")
            && GameOverlaySteamChatView.IsAllowedSteamChatUri("https://login.steampowered.com/jwt/refresh?redir=https%3A%2F%2Fsteamcommunity.com%2Fchat%2F")
            && GameOverlaySteamChatView.IsAllowedSteamChatUri("about:blank")
            && !GameOverlaySteamChatView.IsAllowedSteamChatUri("https://steamcommunity.com/login/home/")
            && !GameOverlaySteamChatView.IsAllowedSteamChatUri("https://example.invalid/chat/")
            && !GameOverlaySteamChatView.IsAllowedSteamChatUri("http://steamcommunity.com/chat/"),
            "Overlay Steam Chat only allows official HTTPS Steam Chat and token refresh routes");

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Overlay fixture','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','overlay-fixture','');
            INSERT INTO GameAchievements(GameCopyId,ExternalId,Name,Description,IsUnlocked,IconUrl)
                VALUES(1,'fixture-unlocked','Fixture achievement','Saved in the local library',1,'https://example.invalid/icon.png');
            """);
        var icons = Path.Combine(library.Root, "Media", "Achievements");
        Directory.CreateDirectory(icons);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("https://example.invalid/icon.png")));
        var iconPath = Path.Combine(icons, hash + ".image");
        var render = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[] { 64, 140, 255, 0 }, 4);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(render));
        using (var output = File.Create(iconPath)) png.Save(output);

        using var friendHttp = new HttpClient();
        using var friends = new FriendsService(library.Store,
            [new FakeFriendSource("Steam", _ => new FriendSourceResult("Steam", "fixture-owner", FriendListState.Complete,
                [new("Steam", "playing", "Playing fixture"), new("Steam", "online", "Online fixture"), new("Steam", "offline", "Offline fixture")],
                [new("Steam", "playing", FriendAvailability.Playing, "Overlay fixture"),
                 new("Steam", "online", FriendAvailability.Online), new("Steam", "offline", FriendAvailability.Offline)], true))],
            new FriendAvatarCache(Path.Combine(library.Root, "Avatars"), friendHttp));
        await friends.StartAsync();
        await friends.RefreshAsync();
        using var steam = new SteamWebApiClient();
        var model = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        var gameWindow = new Window
        {
            Left = -10000, Top = -10000, Width = 800, Height = 500,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize
        };
        gameWindow.Show();
        var now = DateTimeOffset.UtcNow;
        var launch = new GameLaunchSnapshot("fixture", 1, 1, "fixture", "Overlay fixture", GameLaunchState.Running,
            now, Process: new GameProcessEvidence(Environment.ProcessId, 0, "", new WindowInteropHelper(gameWindow).Handle, false))
        {
            ObservedAtUtc = now.AddSeconds(-75)
        };
        var returned = false;
        var game = new Game(1, launch.GameTitle, "Windows", "", "", "", null, "", false, false, 600, now, "",
            [new GameCopy(1, 1, "Steam", "overlay-fixture", "", "", "", 600, now)]);
        var layout = new GameOverlayLayout();
        var browserCreations = 0;
        var steamChatCreations = 0;
        GameOverlayWindow CreateOverlay() => new(launch, game, defaultShortcut, layout, friends,
            model.ReadOverlayAchievementsAsync,
            () =>
            {
                browserCreations++;
                return new DesktopBrowserView(library.DatabasePath, inGameOverlay: true) { DeferWebViewInitializationForTesting = true };
            },
            () =>
            {
                steamChatCreations++;
                return new GameOverlaySteamChatView(model.GetSteamChatSessionAsync, model.GetSteamFriendChatProfileIdsAsync)
                {
                    DeferWebViewInitializationForTesting = true
                };
            },
            () => returned = true);
        var overlay = CreateOverlay();
        try
        {
            Check(overlay.FitToGame(), "The overlay can align to a windowed game");
            overlay.Show();
            Check(overlay.FitToGame(force: true), "The overlay can align after its WPF window is visible");
            overlay.UpdateLayout();
            Check(Math.Abs(overlay.ActualWidth - gameWindow.ActualWidth) <= 1
                && Math.Abs(overlay.ActualHeight - gameWindow.ActualHeight) <= 1,
                $"The overlay spans the game's client area ({overlay.ActualWidth}×{overlay.ActualHeight} over {gameWindow.ActualWidth}×{gameWindow.ActualHeight})");
            Check(((TextBlock)overlay.FindName("SessionText")).Text.StartsWith("00:01:", StringComparison.Ordinal),
                "The elapsed time starts at game observation instead of when the overlay opens");
            Check(overlay.OverviewCategory.IsChecked == true && overlay.AchievementsCategory.IsChecked == false
                && overlay.TimerCategory.IsChecked == false && overlay.FriendsCategory.IsChecked == false
                && overlay.SteamChatCategory.IsChecked == false && overlay.BrowserCategory.IsChecked == false
                && overlay.MinimizeCategory.IsChecked == false
                && browserCreations == 0 && steamChatCreations == 0 && overlay.OverviewPanel.ActualWidth <= 300,
                "The compact overview opens by default and web panels start only on demand");
            Check(overlay.StoreMark.Content is Viewbox { Child: System.Windows.Shapes.Path }
                && System.Windows.Automation.AutomationProperties.GetName(overlay.StoreMark) == "Steam",
                "The overview renders the launched store's logo with an accessible name");

            overlay.AchievementsCategory.IsChecked = true;
            overlay.FriendsCategory.IsChecked = true;
            overlay.UpdateLayout();
            Check(overlay.OverviewPanel.IsVisible && overlay.AchievementsPanel.IsVisible && overlay.ShowsFriends
                && Canvas.GetLeft(overlay.OverviewPanel) == Canvas.GetLeft(overlay.AchievementsPanel)
                && Canvas.GetTop(overlay.OverviewPanel) + overlay.OverviewPanel.Height < Canvas.GetTop(overlay.AchievementsPanel)
                && Canvas.GetLeft(overlay.AchievementsPanel) + overlay.AchievementsPanel.Width <= Canvas.GetLeft(overlay.FriendsPanel),
                "Achievements opens below Overview with Friends in a separate column");
            Check(overlay.FriendsList.Items.Groups is { Count: 3 } groups
                && groups.Cast<CollectionViewGroup>().All(group => group.ItemCount == 1),
                "The friends panel groups playing, online and offline entries from the shared service");

            var entries = overlay.AchievementsList;
            await WaitUntilAsync(() => Task.FromResult(entries.Items.Count == 1), TimeSpan.FromSeconds(5));
            overlay.UpdateLayout();
            Check(overlay.AchievementsStatus.Text == "Logros guardados · 1 de 1 desbloqueados"
                && entries.Items[0] is GameAchievement achievement && achievement.IconUrl == iconPath
                && ControllerDescendants(entries).OfType<Image>().Any(image => image.Source is BitmapSource && image.ActualWidth <= 26),
                "The achievements panel renders the small provider icon from the shared cache");

            overlay.AchievementsCategory.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
            var labelOffset = overlay.AchievementsCategory.TranslatePoint(new Point(overlay.AchievementsCategory.ActualWidth / 2, 0),
                overlay.CategoryDock).X - overlay.CategoryDock.ActualWidth / 2;
            Check(overlay.CategoryHint.Text == "Logros" && overlay.CategoryHint.Background is null
                && overlay.CategoryHintOffset.X == labelOffset,
                "Hovering a category centers its transparent label above the icon");
            overlay.AchievementsCategory.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });

            var summary = overlay.OverviewPanel;
            var drag = (Thumb)summary.Template.FindName("PanelDragHandle", summary);
            drag.RaiseEvent(new DragDeltaEventArgs(100, 60) { RoutedEvent = Thumb.DragDeltaEvent });
            Check(Canvas.GetLeft(summary) == 100 && Canvas.GetTop(summary) == 60,
                "Dragging the top bar moves its panel");
            var close = (Button)overlay.FriendsPanel.Template.FindName("PanelCloseButton", overlay.FriendsPanel);
            close.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!overlay.ShowsFriends && overlay.FriendsCategory.IsChecked == false
                && overlay.OverviewPanel.IsVisible && overlay.AchievementsPanel.IsVisible,
                "The close control affects only its panel and clears its category");

            overlay.TimerCategory.IsChecked = true;
            overlay.UpdateLayout();
            overlay.TimerPreset15Button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(overlay.TimerPanel.IsVisible && overlay.TimerDisplayText.Text == "00:15:00"
                && overlay.TimerMinutesInput.Text == "15",
                "The timer panel opens and applies preset countdown durations");
            overlay.TimerStartPauseButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(layout.Timer.IsCountdownRunning && !overlay.TimerMinutesInput.IsEnabled
                && Equals(overlay.TimerStartPauseButton.Content, "Pausar"),
                "Starting the timer locks duration inputs and switches the action to pause");
            overlay.TimerStopwatchMode.IsChecked = true;
            Check(overlay.TimerCountdownConfig.Visibility == Visibility.Collapsed
                && overlay.TimerDisplayText.Text == "00:00:00",
                "Switching to stopwatch mode hides countdown inputs and displays elapsed time");
            overlay.TimerCountdownMode.IsChecked = true;
            Check(overlay.TimerCountdownConfig.Visibility == Visibility.Visible && layout.Timer.IsCountdownRunning,
                "Returning to countdown mode keeps the running timer intact");

            overlay.SteamChatCategory.IsChecked = true;
            overlay.UpdateLayout();
            var steamChat = (GameOverlaySteamChatView)overlay.SteamChatPanel.Content;
            Check(overlay.SteamChatPanel.IsVisible && steamChatCreations == 1 && !steamChat.IsDisposed,
                "Steam Chat opens lazily as an independent overlay panel");
            var closeSteamChat = (Button)overlay.SteamChatPanel.Template.FindName("PanelCloseButton", overlay.SteamChatPanel);
            closeSteamChat.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!overlay.SteamChatPanel.IsVisible && overlay.SteamChatCategory.IsChecked == false && !steamChat.IsDisposed,
                "Closing the Steam Chat panel keeps its view alive for the current overlay");
            overlay.SteamChatCategory.IsChecked = true;
            Check(ReferenceEquals(overlay.SteamChatPanel.Content, steamChat) && steamChatCreations == 1,
                "Reopening Steam Chat reuses the existing chat view");

            overlay.BrowserCategory.IsChecked = true;
            overlay.UpdateLayout();
            var browser = (DesktopBrowserView)overlay.BrowserPanel.Content;
            await WaitUntilAsync(() => Task.FromResult(browser.TabCount == 1), TimeSpan.FromSeconds(5));
            browser.SubmitAddressForTesting("guía del juego");
            var search = browser.ActiveTabUrl;
            Check(overlay.BrowserPanel.IsVisible && overlay.OverviewPanel.IsVisible && overlay.AchievementsPanel.IsVisible
                && search == "https://www.google.com/search?q=gu%C3%ADa%20del%20juego",
                "The browser opens as an independent panel and searches from the address bar");
            var closeBrowser = (Button)overlay.BrowserPanel.Template.FindName("PanelCloseButton", overlay.BrowserPanel);
            closeBrowser.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(!overlay.BrowserPanel.IsVisible && overlay.BrowserCategory.IsChecked == false
                && browser.ActiveTabUrl == search
                && File.Exists(Path.Combine(library.Root, "WebProfiles", "GameOverlayBrowser", "session.bin"))
                && !Directory.Exists(Path.Combine(library.Root, "WebProfiles", "DesktopBrowser")),
                "Closing the browser panel preserves its tabs in a separate profile");
            overlay.BrowserCategory.IsChecked = true;
            Check(ReferenceEquals(overlay.BrowserPanel.Content, browser) && browserCreations == 1,
                "Showing the browser again reuses its open page");

            var minimizeIcon = overlay.MinimizeCategory.Content;
            overlay.MinimizeCategory.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var restoreIcon = overlay.MinimizeCategory.Content;
            Check(!overlay.OverviewPanel.IsVisible && !overlay.AchievementsPanel.IsVisible
                && !overlay.TimerPanel.IsVisible && !overlay.SteamChatPanel.IsVisible && !overlay.BrowserPanel.IsVisible
                && overlay.MinimizeCategory.IsChecked == true
                && !ReferenceEquals(minimizeIcon, restoreIcon)
                && System.Windows.Automation.AutomationProperties.GetName(overlay.MinimizeCategory) == "Restaurar ventanas",
                "Minimizing windows hides all open panels and toggles the dock button to restore with an up arrow");
            overlay.MinimizeCategory.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(overlay.OverviewPanel.IsVisible && overlay.AchievementsPanel.IsVisible
                && overlay.TimerPanel.IsVisible && overlay.SteamChatPanel.IsVisible && overlay.BrowserPanel.IsVisible
                && overlay.MinimizeCategory.IsChecked == false
                && ReferenceEquals(overlay.MinimizeCategory.Content, minimizeIcon)
                && System.Windows.Automation.AutomationProperties.GetName(overlay.MinimizeCategory) == "Minimizar ventanas"
                && ReferenceEquals(overlay.BrowserPanel.Content, browser) && browserCreations == 1
                && ReferenceEquals(overlay.SteamChatPanel.Content, steamChat) && steamChatCreations == 1,
                "Restoring minimized windows brings back the exact open panels and down arrow without recreating web views");

            overlay.MinimizeCategory.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            overlay.TimerCategory.IsChecked = true;
            Check(overlay.TimerPanel.IsVisible && !overlay.OverviewPanel.IsVisible
                && overlay.MinimizeCategory.IsChecked == false && layout.MinimizedPanels.Count == 0,
                "Opening an individual panel while minimized clears the minimized snapshot");
            overlay.TimerCategory.IsChecked = false;
            overlay.MinimizeCategory.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(overlay.MinimizeCategory.IsChecked == false,
                "Clicking minimize with no open or minimized panels leaves it unchecked");
            overlay.OverviewCategory.IsChecked = true;
            overlay.AchievementsCategory.IsChecked = true;
            overlay.TimerCategory.IsChecked = true;
            overlay.SteamChatCategory.IsChecked = true;
            overlay.BrowserCategory.IsChecked = true;

            overlay.Close();
            overlay = CreateOverlay();
            overlay.FitToGame();
            overlay.Show();
            overlay.FitToGame(force: true);
            overlay.UpdateLayout();
            Check(Math.Abs(Canvas.GetLeft(overlay.OverviewPanel) - 100) < 1
                && Math.Abs(Canvas.GetTop(overlay.OverviewPanel) - 60) < 1
                && overlay.AchievementsCategory.IsChecked == true && !overlay.ShowsFriends
                && overlay.TimerCategory.IsChecked == true && layout.Timer.IsCountdownRunning,
                "Panel positions, visibility, and running timer survive reopening during the same launch");
            var restoredBrowser = (DesktopBrowserView)overlay.BrowserPanel.Content;
            await WaitUntilAsync(() => Task.FromResult(restoredBrowser.ActiveTabUrl == search), TimeSpan.FromSeconds(5));
            Check(overlay.BrowserPanel.IsVisible && browser.TabCount == 0 && browserCreations == 2
                && overlay.SteamChatPanel.IsVisible && steamChat.IsDisposed && steamChatCreations == 2,
                "Closing the overlay disposes web panels and reopening restores them");

            overlay.MinimizeCategory.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            overlay.Close();
            overlay = CreateOverlay();
            overlay.FitToGame();
            overlay.Show();
            overlay.FitToGame(force: true);
            overlay.UpdateLayout();
            Check(overlay.MinimizeCategory.IsChecked == true && !overlay.OverviewPanel.IsVisible,
                "Minimized windows state survives reopening the overlay during the same launch");
            overlay.MinimizeCategory.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Check(overlay.OverviewPanel.IsVisible && overlay.TimerPanel.IsVisible
                && overlay.SteamChatPanel.IsVisible && overlay.BrowserPanel.IsVisible,
                "Restoring after reopening the overlay brings back the minimized panels");

            overlay.FriendsCategory.IsChecked = true;
            gameWindow.Width = 1280;
            gameWindow.Height = 720;
            overlay.FitToGame();
            overlay.UpdateLayout();
            Check(Canvas.GetLeft(overlay.TimerPanel) == Canvas.GetLeft(overlay.AchievementsPanel)
                && Canvas.GetTop(overlay.AchievementsPanel) + overlay.AchievementsPanel.Height < Canvas.GetTop(overlay.TimerPanel)
                && Math.Abs((Canvas.GetLeft(overlay.SteamChatPanel) + overlay.SteamChatPanel.Width)
                    - (Canvas.GetLeft(overlay.FriendsPanel) + overlay.FriendsPanel.Width)) < 1
                && Canvas.GetTop(overlay.FriendsPanel) + overlay.FriendsPanel.Height < Canvas.GetTop(overlay.SteamChatPanel),
                "Timer opens below Achievements in the left column and Steam Chat opens below Friends in the right column");

            gameWindow.Width = 1920;
            gameWindow.Height = 1080;
            overlay.FitToGame();
            overlay.UpdateLayout();
            Check(Math.Abs(overlay.BrowserPanel.Width - 800) < 1 && Math.Abs(overlay.BrowserPanel.Height - 570) < 1
                && Math.Abs(overlay.SteamChatPanel.Width - 700) < 1 && overlay.SteamChatPanel.Height >= 450
                && Canvas.GetLeft(overlay.AchievementsPanel) + overlay.AchievementsPanel.Width < Canvas.GetLeft(overlay.BrowserPanel)
                && Canvas.GetLeft(overlay.BrowserPanel) + overlay.BrowserPanel.Width < Canvas.GetLeft(overlay.SteamChatPanel),
                "At 1080p, Browser sizes to 800x570 between Achievements and Steam Chat (700 wide) without overlapping");

            gameWindow.Width = 470;
            gameWindow.Height = 320;
            overlay.FitToGame();
            overlay.UpdateLayout();
            Check(new[] { overlay.OverviewPanel, overlay.AchievementsPanel, overlay.TimerPanel, overlay.SteamChatPanel, overlay.BrowserPanel }.All(panel =>
                Canvas.GetLeft(panel) >= 0 && Canvas.GetLeft(panel) + panel.Width <= overlay.PanelArea.ActualWidth + 1
                && Canvas.GetTop(panel) >= 0 && Canvas.GetTop(panel) + panel.Height <= overlay.PanelArea.ActualHeight + 1),
                "Moved panels stay reachable when the game window shrinks");

            ((Button)overlay.FindName("ReturnButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(returned, "Return to game calls the overlay's return action");
        }
        finally
        {
            overlay.Close();
            gameWindow.Close();
            model.Dispose();
        }

        await CheckControllerGameOverlayAsync();
        await CheckDesktopControllerOverlayCoexistenceAsync();
    }

    private static async Task CheckControllerGameOverlayAsync()
    {
        var nodes = new List<OverlaySpatialNode>
        {
            new("OverviewPanel", new Rect(0, 0, 300, 200)),
            new("AchievementsPanel", new Rect(0, 212, 340, 330)),
            new("BrowserPanel", new Rect(360, 0, 800, 570)),
            new("AudioPanel", new Rect(570, 582, 380, 255)),
            new("FriendsPanel", new Rect(1500, 126, 285, 420))
        };
        Check(GameOverlaySpatialNavigation.FindNext(nodes[0].Bounds, nodes.Skip(1).ToList(), ControllerAction.Down) == "AchievementsPanel"
            && GameOverlaySpatialNavigation.FindNext(nodes[0].Bounds, nodes.Skip(1).ToList(), ControllerAction.Right) == "BrowserPanel"
            && GameOverlaySpatialNavigation.FindNext(nodes[2].Bounds, nodes.Where(n => n.Id != "BrowserPanel").ToList(), ControllerAction.Down) == "AudioPanel"
            && GameOverlaySpatialNavigation.FindNext(nodes[2].Bounds, nodes.Where(n => n.Id != "BrowserPanel").ToList(), ControllerAction.Right) == "FriendsPanel"
            && GameOverlaySpatialNavigation.FindNext(nodes[4].Bounds, nodes.Where(n => n.Id != "FriendsPanel").ToList(), ControllerAction.Left) == "BrowserPanel"
            && GameOverlaySpatialNavigation.FindFromRail(50, nodes) == "OverviewPanel",
            "2D spatial navigation picks contiguous panels left, right, up, down, and from the left rail");

        var terminateCount = 0;
        var minimizedWindows = new List<nint>();
        var restoredTargets = new List<nint>();
        var steamSuppressor = new SteamOverlaySuppressor
        {
            RunSynchronouslyForTesting = true,
            TerminateOverlayProcesses = () => terminateCount++,
            MinimizeWindow = hwnd => minimizedWindows.Add(hwnd),
            ReadWindowProcessName = hwnd => hwnd == new nint(0x57EA) ? "steamwebhelper" : hwnd == new nint(0x57EB) ? "steam" : "notepad"
        };
        steamSuppressor.NotifyGamepadActiveOnGame(100, new nint(0x1000));
        steamSuppressor.NotifyGamepadActiveOnGame(500, new nint(0x1000));
        Check(terminateCount == 1 && !steamSuppressor.IsActive(500),
            "Proactive gamepad presence on a game terminates Steam overlay UI without activating Steam client window minimization");
        steamSuppressor.NotifyGuidePressed(1000, new nint(0x1000));
        Check(terminateCount == 2 && steamSuppressor.IsActive(1000),
            "Pressing PS/Xbox Guide activates Steam overlay suppression and terminates GameOverlayUI");
        var interceptedOverlay = steamSuppressor.Tick(1050, new nint(0x57EA), new nint(0x2000), restoredTargets.Add);
        var ignoredOther = steamSuppressor.Tick(1060, new nint(0x9999), new nint(0x2000), restoredTargets.Add);
        steamSuppressor.NotifyGuideReleased(1100);
        var interceptedAfterClose = steamSuppressor.Tick(1200, new nint(0x57EB), 0, restoredTargets.Add);
        Check(interceptedOverlay && !ignoredOther && interceptedAfterClose
            && minimizedWindows.SequenceEqual([new nint(0x57EA), new nint(0x57EB)])
            && restoredTargets.SequenceEqual([new nint(0x2000), new nint(0x1000)])
            && !steamSuppressor.IsActive(3500),
            "Steam overlay suppressor minimizes Steam focus grabs, restores focus to overlay or game, ignores other apps, and expires after release");

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        using var friendHttp = new HttpClient();
        using var friends = new FriendsService(library.Store, [], new FriendAvatarCache(Path.Combine(library.Root, "Avatars"), friendHttp));
        await friends.StartAsync();
        using var steam = new SteamWebApiClient();
        var model = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        var gameWindow = new Window
        {
            Left = -10000, Top = -10000, Width = 1920, Height = 1080,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize
        };
        gameWindow.Show();
        var now = DateTimeOffset.UtcNow;
        var launch = new GameLaunchSnapshot("controller-fixture", 1, 1, "fixture", "Controller Overlay Fixture", GameLaunchState.Running,
            now, Process: new GameProcessEvidence(Environment.ProcessId, 0, "", new WindowInteropHelper(gameWindow).Handle, false))
        {
            ObservedAtUtc = now.AddSeconds(-40)
        };
        var game = new Game(1, launch.GameTitle, "Windows", "", "", "", null, "", false, false, 1200, now, "",
            [new GameCopy(1, 1, "Steam", "controller-fixture", "", "", "", 1200, now)]);
        var layout = new GameOverlayLayout();
        var mixer = new FakeOverlayAudioMixer(gameVolume: 0.70f, systemVolume: 0.80f);
        var normalCloseCalls = 0;
        var forceCloseCalls = 0;
        var returnedCount = 0;
        var overlay = new GameOverlayWindow(launch, game, GameOverlayShortcut.Default, layout, friends,
            model.ReadOverlayAchievementsAsync,
            () => new DesktopBrowserView(library.DatabasePath, inGameOverlay: true) { DeferWebViewInitializationForTesting = true },
            () => new GameOverlaySteamChatView(model.GetSteamChatSessionAsync, model.GetSteamFriendChatProfileIdsAsync)
            {
                DeferWebViewInitializationForTesting = true
            },
            () => returnedCount++,
            presentationMode: GameOverlayPresentationMode.Controller,
            playStationController: true,
            audioMixer: mixer,
            requestNormalClose: _ =>
            {
                normalCloseCalls++;
                return Task.FromResult(GameCloseResult.StillRunning);
            },
            forceClose: () =>
            {
                forceCloseCalls++;
                return GameCloseResult.Closed;
            })
        {
            DisableAnimationsForTesting = true
        };
        try
        {
            overlay.FitToGame();
            overlay.Show();
            overlay.FitToGame(force: true);
            overlay.UpdateLayout();

            var railOrigin = overlay.ControllerRail.TranslatePoint(new Point(0, 0), overlay);
            var railCenterY = railOrigin.Y + overlay.ControllerRail.ActualHeight / 2;
            Check(overlay.PresentationMode == GameOverlayPresentationMode.Controller
                && overlay.ControllerRail.Visibility == Visibility.Visible
                && overlay.ControllerRail.VerticalAlignment == VerticalAlignment.Center
                && Math.Abs(railCenterY - overlay.ActualHeight / 2) <= 4
                && overlay.ControllerTopRightCard.Visibility == Visibility.Visible
                && overlay.DesktopHeader.Visibility == Visibility.Collapsed
                && overlay.CategoryDock.Visibility == Visibility.Collapsed
                && overlay.ControllerRailCount == 10
                && overlay.ControllerGuideText.Text == "PS",
                "Controller overlay hides desktop chrome and renders the vertically centered left icon rail and top-right PlayStation status card");

            overlay.SetControllerFamily(false);
            Check(overlay.ControllerGuideText.Text == "Xbox",
                "Controller overlay adapts its guide badge to Xbox when an Xbox controller is active");
            overlay.SetControllerFamily(true);

            Check(overlay.FocusScope == OverlayFocusScope.Rail
                && overlay.GetControllerRailTargetWidth(0) > 180
                && overlay.GetControllerRailTargetWidth(1) < 60,
                "The focused left-rail icon expands horizontally to reveal its label while inactive icons stay compact");

            Check(GameOverlayController.NativeInputStructSize == (IntPtr.Size == 8 ? 40 : 28),
                "Win32 INPUT struct matches the native ABI size for foreground activation fallback");

            var router = new OverlayGamepadInputRouter();
            // Simulate opening the overlay while Confirm is still held and Right stick has resting drift (> 6000)
            router.Dispatch(overlay, new ControllerSample([ControllerAction.Confirm], 0, 0, 9000, 0, 0, 0), 100);
            router.Dispatch(overlay, new ControllerSample([ControllerAction.Confirm], 0, 0, 9000, 0, 0, 0), 120);
            Check(overlay.OverviewPanel.IsVisible && overlay.SelectedRailIndex == 0,
                "Buttons already held when the overlay opens are suppressed until released");
            router.Dispatch(overlay, new ControllerSample([ControllerAction.Down], 0, 0, 9000, 0, 0, 0), 140);
            Check(overlay.SelectedRailIndex == 1
                && overlay.GetControllerRailTargetWidth(1) > 180
                && overlay.GetControllerRailTargetWidth(0) < 60,
                "Moving down the left rail works immediately even with resting stick drift, collapsing the previous tile and expanding the selected tile");
            router.Dispatch(overlay, new ControllerSample([ControllerAction.Confirm], 0, 0, 9000, 0, 0, 0), 160); // open Achievements
            overlay.HandleControllerAction(ControllerAction.Down); // Timer (2)
            overlay.HandleControllerAction(ControllerAction.Down); // Friends (3)
            overlay.HandleControllerAction(ControllerAction.Confirm); // open Friends
            overlay.HandleControllerAction(ControllerAction.Down); // SteamChat (4)
            overlay.HandleControllerAction(ControllerAction.Down); // Browser (5)
            overlay.HandleControllerAction(ControllerAction.Down); // Audio (6)
            overlay.HandleControllerAction(ControllerAction.Confirm); // open Audio
            overlay.UpdateLayout();

            Check(overlay.AchievementsPanel.IsVisible && overlay.FriendsPanel.IsVisible && overlay.AudioPanel.IsVisible
                && Canvas.GetTop(overlay.FriendsPanel) >= 100,
                "Opening sections from the controller rail shows Achievements, Friends (below top-right card), and Audio");

            // Jump from rail into spatial panel selection (AchievementsPanel is adjacent to the Audio rail slot)
            overlay.HandleControllerAction(ControllerAction.Right);
            Check(overlay.FocusScope == OverlayFocusScope.PanelSelect
                && ReferenceEquals(overlay.SelectedPanel, overlay.AchievementsPanel)
                && OverlayPanelFocus.GetState(overlay.SelectedPanel) == OverlayPanelFocusState.Selected,
                "Pressing Right from the left rail selects the adjacent panel frame before entering its content");

            // Navigate spatially Up -> Overview, Down -> Achievements, Down -> AudioPanel
            overlay.HandleControllerAction(ControllerAction.Up);
            Check(ReferenceEquals(overlay.SelectedPanel, overlay.OverviewPanel),
                "Up moves spatially from Achievements to Overview");
            overlay.HandleControllerAction(ControllerAction.Down);
            Check(ReferenceEquals(overlay.SelectedPanel, overlay.AchievementsPanel),
                "Down moves spatially back from Overview to Achievements");
            overlay.HandleControllerAction(ControllerAction.Down);
            Check(ReferenceEquals(overlay.SelectedPanel, overlay.AudioPanel) && overlay.FocusScope == OverlayFocusScope.PanelSelect,
                "Down moves spatially from Achievements to the Audio mixer panel");

            // Enter AudioPanel (Level 2) and adjust both Game and PC audio
            overlay.HandleControllerAction(ControllerAction.Confirm);
            Check(overlay.FocusScope == OverlayFocusScope.PanelContent
                && OverlayPanelFocus.GetState(overlay.AudioPanel) == OverlayPanelFocusState.Active
                && overlay.AudioRowIndex == 0,
                "Confirm enters the selected panel so the controller operates its inner controls");

            overlay.HandleControllerAction(ControllerAction.Left);
            Check(Math.Abs(mixer.GameVolume - 0.65f) < 0.01f && overlay.AudioGamePercentText.Text == "65%",
                "Left decreases the running game's audio volume by 5%");
            overlay.HandleControllerAction(ControllerAction.Confirm);
            Check(mixer.GameMuted, "Confirm toggles mute on the game audio channel");
            overlay.HandleControllerAction(ControllerAction.Right);
            Check(!mixer.GameMuted && Math.Abs(mixer.GameVolume - 0.70f) < 0.01f,
                "Increasing volume unmutes and raises the game audio channel");

            overlay.HandleControllerAction(ControllerAction.Down);
            Check(overlay.AudioRowIndex == 1, "Down moves to the PC master audio row inside the mixer");
            overlay.HandleControllerAction(ControllerAction.Left);
            overlay.HandleControllerAction(ControllerAction.Confirm);
            Check(Math.Abs(mixer.SystemVolume - 0.75f) < 0.01f && mixer.SystemMuted && overlay.AudioSystemPercentText.Text == "75%",
                "Controller controls adjust and mute the PC master audio channel");

            // Back exits PanelContent -> PanelSelect (does NOT close overlay yet)
            overlay.HandleControllerAction(ControllerAction.Back);
            Check(overlay.FocusScope == OverlayFocusScope.PanelSelect && returnedCount == 0
                && OverlayPanelFocus.GetState(overlay.AudioPanel) == OverlayPanelFocusState.Selected,
                "Pressing Back inside a panel exits to panel selection so the player can switch panels");

            // Switch to another contiguous panel (Right -> FriendsPanel), then Back closes overlay
            overlay.HandleControllerAction(ControllerAction.Right);
            Check(ReferenceEquals(overlay.SelectedPanel, overlay.FriendsPanel),
                "After exiting a panel with Back, D-pad moves to the adjacent Friends panel");
            overlay.HandleControllerAction(ControllerAction.Back);
            Check(returnedCount == 1,
                "Pressing Back while selecting a panel closes the overlay and returns to the game");

            // Return to rail and test Close Game confirmation flow
            overlay.HandleControllerAction(ControllerAction.Left);
            overlay.HandleControllerAction(ControllerAction.Left);
            overlay.HandleControllerAction(ControllerAction.Left);
            Check(overlay.FocusScope == OverlayFocusScope.Rail,
                "Moving Left past the leftmost panel returns focus smoothly to the left rail");

            // Test compact console virtual keyboard in Browser and Steam Chat
            var typedWebText = new List<string>();
            var sentWebKeys = new List<ushort>();
            overlay.SendWebTextForTesting = text => typedWebText.Add(text);
            overlay.SendWebKeyForTesting = (key, _, _) => sentWebKeys.Add(key);

            overlay.BrowserCategory.IsChecked = true;
            overlay.SteamChatCategory.IsChecked = true;
            overlay.UpdateLayout();
            var controllerBrowser = (DesktopBrowserView)overlay.BrowserPanel.Content;
            var controllerSteamChat = (GameOverlaySteamChatView)overlay.SteamChatPanel.Content;
            await WaitUntilAsync(() => Task.FromResult(controllerBrowser.TabCount == 1), TimeSpan.FromSeconds(5));

            // 1) Browser address bar focus opens compact virtual keyboard, types, backspaces, and navigates
            controllerBrowser.FocusAddressBarForVirtualKeyboard();
            overlay.UpdateLayout();
            Check(overlay.IsVirtualKeyboardVisible
                && overlay.ActiveKeyboardTarget == OverlayKeyboardTarget.BrowserAddress
                && overlay.ControllerPointerCanvas.Visibility == Visibility.Collapsed
                && overlay.VirtualKeyboard is { MaxWidth: <= 480 }
                && overlay.FocusScope == OverlayFocusScope.PanelContent
                && ReferenceEquals(overlay.SelectedPanel, overlay.BrowserPanel),
                "Focusing the browser address bar opens the compact console virtual keyboard and hides the virtual cursor");
            controllerBrowser.ClearAddressText();
            overlay.HandleControllerAction(ControllerAction.Confirm); // 'q'
            overlay.HandleControllerAction(ControllerAction.Right);   // 'w'
            overlay.HandleControllerAction(ControllerAction.Confirm); // 'w'
            overlay.HandleControllerAction(ControllerAction.Context); // backspace -> 'q'
            Check(controllerBrowser.AddressText == "q",
                "Controller actions type and erase characters in the browser address bar through the compact virtual keyboard");
            overlay.HandleControllerAction(ControllerAction.Menu); // submit
            Check(!overlay.IsVirtualKeyboardVisible
                && controllerBrowser.ActiveTabUrl == "https://www.google.com/search?q=q"
                && overlay.ControllerPointerCanvas.Visibility == Visibility.Visible,
                "Submitting the address bar navigates, closes the compact keyboard, and restores the virtual cursor");

            // 2) Clicking a web text field inside Browser opens compact virtual keyboard and routes stick navigation to keys
            controllerBrowser.NotifyWebTextFieldFocusForTesting(true);
            overlay.UpdateLayout();
            Check(overlay.IsVirtualKeyboardVisible && overlay.ActiveKeyboardTarget == OverlayKeyboardTarget.BrowserPage,
                "Clicking a text field inside the overlay browser opens the compact virtual keyboard for the page");
            var keyboardRouter = new OverlayGamepadInputRouter();
            keyboardRouter.Dispatch(overlay, ControllerSample.Empty, 100);
            // Move right with left stick deflected (> 6000) to verify stick directions navigate the keyboard rather than the cursor
            keyboardRouter.Dispatch(overlay, new ControllerSample([ControllerAction.Right], 25000, 0, 0, 0, 0, 0), 120);
            keyboardRouter.Dispatch(overlay, new ControllerSample([ControllerAction.Confirm], 0, 0, 0, 0, 0, 0), 140);
            keyboardRouter.Dispatch(overlay, new ControllerSample([ControllerAction.Menu], 0, 0, 0, 0, 0, 0), 160);
            Check(typedWebText.SequenceEqual(["w"]) && sentWebKeys.Contains((ushort)0x0D) && !overlay.IsVirtualKeyboardVisible,
                "Stick directions navigate the compact virtual keyboard in web panels and Menu submits Enter to the page");

            // 3) Clicking a text field inside Steam Chat opens compact virtual keyboard and Back closes only the keyboard
            typedWebText.Clear();
            sentWebKeys.Clear();
            controllerSteamChat.NotifyWebTextFieldFocusForTesting(true);
            overlay.UpdateLayout();
            Check(overlay.IsVirtualKeyboardVisible
                && overlay.ActiveKeyboardTarget == OverlayKeyboardTarget.SteamChat
                && ReferenceEquals(overlay.SelectedPanel, overlay.SteamChatPanel)
                && overlay.ControllerPointerCanvas.Visibility == Visibility.Collapsed,
                "Clicking a text input inside Steam Chat opens the compact console virtual keyboard");
            overlay.HandleControllerAction(ControllerAction.Confirm); // 'q'
            Check(typedWebText.SequenceEqual(["q"]),
                "Typing on the compact virtual keyboard dispatches text into Steam Chat");
            overlay.HandleControllerAction(ControllerAction.Back);
            Check(!overlay.IsVirtualKeyboardVisible
                && overlay.FocusScope == OverlayFocusScope.PanelContent
                && ReferenceEquals(overlay.SelectedPanel, overlay.SteamChatPanel)
                && overlay.ControllerPointerCanvas.Visibility == Visibility.Visible,
                "Pressing Back closes the compact virtual keyboard while staying inside Steam Chat with the virtual cursor restored");

            // Exit Steam Chat back to the left rail before Close Game confirmation flow
            overlay.HandleControllerAction(ControllerAction.Back); // PanelContent -> PanelSelect
            overlay.BrowserCategory.IsChecked = false;
            overlay.SteamChatCategory.IsChecked = false;
            for (var step = 0; step < 5 && overlay.FocusScope != OverlayFocusScope.Rail; step++)
                overlay.HandleControllerAction(ControllerAction.Left);
            Check(overlay.FocusScope == OverlayFocusScope.Rail,
                "Returning to the left rail succeeds after using the compact virtual keyboard");

            for (var step = 0; step < overlay.ControllerRailCount && overlay.SelectedRailIndex < overlay.ControllerRailCount - 1; step++)
                overlay.HandleControllerAction(ControllerAction.Down);
            overlay.HandleControllerAction(ControllerAction.Confirm);
            Check(overlay.IsCloseConfirmationVisible && overlay.FocusScope == OverlayFocusScope.CloseConfirm,
                "Selecting Close game opens the integrated confirmation screen");

            overlay.HandleControllerAction(ControllerAction.Back);
            Check(!overlay.IsCloseConfirmationVisible && overlay.FocusScope == OverlayFocusScope.Rail && normalCloseCalls == 0,
                "Pressing Back cancels the close-game confirmation without closing the game");

            overlay.HandleControllerAction(ControllerAction.Confirm);
            overlay.HandleControllerAction(ControllerAction.Right); // focus Confirm
            overlay.HandleControllerAction(ControllerAction.Confirm); // triggers normal close -> StillRunning
            await WaitUntilAsync(() => Task.FromResult(overlay.CloseGameForceButton.Visibility == Visibility.Visible), TimeSpan.FromSeconds(3));
            Check(normalCloseCalls == 1 && overlay.CloseGameForceButton.Visibility == Visibility.Visible,
                "If the game stays running after normal close, the confirmation screen offers Force close");

            overlay.HandleControllerAction(ControllerAction.Confirm); // force close -> Closed (closes overlay)
            Check(forceCloseCalls == 1 && !overlay.IsVisible,
                "Confirming force close closes the game and dismisses the overlay");
        }
        finally
        {
            if (overlay.IsVisible) overlay.Close();
            gameWindow.Close();
            model.Dispose();
        }
    }

    private static async Task CheckDesktopControllerOverlayCoexistenceAsync()
    {
        Check(!GameOverlayController.IsConflictingNonModifierVirtualKey(0xC3)
            && !GameOverlayController.IsConflictingNonModifierVirtualKey(0xDA)
            && !GameOverlayController.IsConflictingNonModifierVirtualKey(0xE7)
            && GameOverlayController.IsConflictingNonModifierVirtualKey(0x2E)
            && GameOverlayController.IsConflictingNonModifierVirtualKey(0x4C)
            && GameOverlayController.IsConflictingNonModifierVirtualKey(0xE2),
            "Gamepad and packet virtual keys do not conflict with Ctrl+Alt while real keyboard shortcut keys still do");

        using (var lease1 = SdlGamepadBackend.AcquireShared())
        using (var lease2 = SdlGamepadBackend.AcquireShared())
        {
            lease1.Dispose();
            var sample = lease2.ReadSample();
            Check(sample.Actions is not null,
                "Disposing one shared SDL gamepad lease keeps the shared backend usable for the other consumer");
        }

        var suppressOverlayReturn = true;
        var bgReturnRaised = 0;
        using (var fakeBgBackend = new FakeOverlayGamepadBackend())
        using (var consoleInput = new ControllerInputService(fakeBgBackend)
        {
            OwnsFocus = () => false,
            SuppressBackgroundReturn = () => suppressOverlayReturn
        })
        {
            consoleInput.BackgroundReturnRequested += () => bgReturnRaised++;
            fakeBgBackend.NextSample = new ControllerSample([ControllerAction.LeftStickClick, ControllerAction.RightStickClick], 0, 0, 0, 0, 0, 0);
            var method = typeof(ControllerInputService).GetMethod("PollBackgroundReturnShortcut",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var t0 = DateTime.UtcNow;
            method.Invoke(consoleInput, [fakeBgBackend.NextSample.Actions, false, t0]);
            method.Invoke(consoleInput, [fakeBgBackend.NextSample.Actions, false, t0.AddSeconds(2)]);
            Check(bgReturnRaised == 0,
                "Console background return shortcut (L3+R3) stays suppressed while the in-game overlay is open");
            suppressOverlayReturn = false;
            method.Invoke(consoleInput, [fakeBgBackend.NextSample.Actions, false, t0.AddSeconds(3)]);
            method.Invoke(consoleInput, [fakeBgBackend.NextSample.Actions, false, t0.AddSeconds(5)]);
            Check(bgReturnRaised == 1,
                "Console background return shortcut resumes once the in-game overlay closes");
        }

        await CheckGameOverlayControllerAsync();
    }

    private static async Task CheckGameOverlayControllerAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        await library.SqlAsync("""
            INSERT INTO Games(Id,Title,Platform,ExecutablePath,AddedAtUtc) VALUES(1,'Coexistence fixture','Windows','','2026-01-01');
            INSERT INTO GameCopies(Id,GameId,Store,ExternalId,LaunchTarget) VALUES(1,1,'Steam','coex-fixture','');
            """);
        using var steam = new SteamWebApiClient();
        var launcher = new GameLaunchService(library.Store);
        var model = new MainViewModel(library.Store, launcher,
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        var launcherHost = new Window
        {
            Left = -10000, Top = -10000, Width = 300, Height = 200,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None
        };
        var gameWindow = new Window
        {
            Left = -10000, Top = -10000, Width = 960, Height = 540,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize
        };
        var ownedPopup = new Window
        {
            Left = -10000, Top = -10000, Width = 640, Height = 360,
            ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize
        };
        launcherHost.Show();
        gameWindow.Show();
        ownedPopup.Owner = gameWindow;
        ownedPopup.Show();

        var gameHwnd = new WindowInteropHelper(gameWindow).Handle;
        var ownedHwnd = new WindowInteropHelper(ownedPopup).Handle;
        using var currentProcess = System.Diagnostics.Process.GetCurrentProcess();
        var evidence = new GameProcessEvidence(
            currentProcess.Id,
            currentProcess.StartTime.ToUniversalTime().Ticks,
            Environment.ProcessPath!,
            gameHwnd,
            false);
        var launch = new GameLaunchSnapshot("coex-launch", 1, 1, "coex", "Coexistence fixture",
            GameLaunchState.Running, DateTimeOffset.UtcNow, Process: evidence);
        launcher.SetLaunchForTesting(launch);

        var gamepad = new FakeOverlayGamepadBackend { HasGamepad = true, PlayStation = true };
        var mixer = new FakeOverlayAudioMixer(0.8f, 0.9f);
        using var controller = new GameOverlayController(launcherHost, model, null, gamepad, mixer)
        {
            SkipNativeFocusForTesting = true
        };
        controller.SteamSuppressor.RunSynchronouslyForTesting = true;
        controller.SteamSuppressor.TerminateOverlayProcesses = () => { };

        nint currentForeground = gameHwnd;
        long currentTick = 1000;
        var downKeys = new HashSet<int>();
        controller.ReadForegroundWindow = () => currentForeground;
        controller.ReadKeyDown = vk => downKeys.Contains(vk);
        controller.ReadTickCount = () => currentTick;

        void Step(long deltaMs = 16)
        {
            currentTick += deltaMs;
            controller.PollNowForTesting();
        }

        void PressAndReleaseCtrlAlt()
        {
            downKeys.Clear();
            Step();
            downKeys.Add(0x11); // VK_CONTROL
            downKeys.Add(0x12); // VK_MENU
            Step();
            downKeys.Clear();
            Step();
        }

        try
        {
            controller.Configure(true, GameOverlayShortcut.Default);

            // 1) Ctrl+Alt opens Desktop overlay even when a gamepad is connected and VK_GAMEPAD_A (0xC3) is down
            downKeys.Clear();
            Step();
            downKeys.Add(0x11);
            downKeys.Add(0x12);
            downKeys.Add(0xC3); // VK_GAMEPAD_A must not cancel Ctrl+Alt
            Step();
            downKeys.Remove(0x11);
            downKeys.Remove(0x12);
            Step();
            downKeys.Clear();
            Check(controller.IsOverlayOpen && controller.CurrentOverlay?.PresentationMode == GameOverlayPresentationMode.Desktop,
                "Ctrl+Alt opens the Desktop overlay even while a gamepad is connected and reporting gamepad virtual keys");

            // 2) Calling Configure again with identical settings does not close an already-open overlay
            controller.Configure(true, GameOverlayShortcut.Default);
            Check(controller.IsOverlayOpen && controller.CurrentOverlay?.PresentationMode == GameOverlayPresentationMode.Desktop,
                "Idempotent Configure with unchanged settings keeps the active Desktop overlay open");

            // 3) Ctrl+Alt closes the Desktop overlay
            currentForeground = controller.CurrentOverlay!.Handle;
            PressAndReleaseCtrlAlt();
            Check(!controller.IsOverlayOpen,
                "Pressing Ctrl+Alt while the Desktop overlay is open closes it cleanly");

            // 4) Owned child/popup game window also triggers Desktop overlay via Ctrl+Alt
            currentForeground = ownedHwnd;
            PressAndReleaseCtrlAlt();
            Check(controller.IsOverlayOpen && controller.CurrentOverlay?.PresentationMode == GameOverlayPresentationMode.Desktop,
                "Ctrl+Alt opens the Desktop overlay when an owned window of the tracked game is in the foreground");
            currentForeground = controller.CurrentOverlay!.Handle;
            PressAndReleaseCtrlAlt();
            Check(!controller.IsOverlayOpen, "Closing Desktop overlay from owned game window succeeds");

            // 5) Switching between Controller overlay (Guide) and Desktop overlay (Ctrl+Alt) works seamlessly
            currentForeground = gameHwnd;
            Step();
            gamepad.NextSample = new ControllerSample([ControllerAction.Guide], 0, 0, 0, 0, 0, 0);
            Step();
            gamepad.NextSample = ControllerSample.Empty;
            Step();
            Check(controller.IsOverlayOpen && controller.CurrentOverlay?.PresentationMode == GameOverlayPresentationMode.Controller,
                "Pressing Guide opens the Controller overlay");

            currentForeground = controller.CurrentOverlay!.Handle;
            PressAndReleaseCtrlAlt();
            Check(!controller.IsOverlayOpen,
                "Pressing Ctrl+Alt closes an open Controller overlay without deadlock");

            currentForeground = gameHwnd;
            PressAndReleaseCtrlAlt();
            Check(controller.IsOverlayOpen && controller.CurrentOverlay?.PresentationMode == GameOverlayPresentationMode.Desktop,
                "Ctrl+Alt reopens the Desktop overlay right after using the Controller overlay");
            currentForeground = controller.CurrentOverlay!.Handle;
            PressAndReleaseCtrlAlt();

            // 6) A failing gamepad backend never blocks Ctrl+Alt
            gamepad.ThrowOnRead = new EntryPointNotFoundException("Simulated SDL failure");
            currentForeground = gameHwnd;
            PressAndReleaseCtrlAlt();
            Check(controller.IsOverlayOpen && controller.CurrentOverlay?.PresentationMode == GameOverlayPresentationMode.Desktop,
                "A failing gamepad backend is isolated and never blocks Ctrl+Alt from opening the Desktop overlay");
            controller.Dispose();

            // 7) An overlay controller that owns its shared SDL gamepad lease releases it as soon as the game exits
            using var ownedController = new GameOverlayController(launcherHost, model, null, gamepadBackend: null, mixer)
            {
                SkipNativeFocusForTesting = true,
                ReadForegroundWindow = () => gameHwnd,
                ReadKeyDown = _ => false,
                ReadTickCount = () => 10_000
            };
            var baselineRefs = SdlGamepadBackend.SharedRefCountForTesting;
            ownedController.Configure(true, GameOverlayShortcut.Default);
            ownedController.PollNowForTesting();
            Check(SdlGamepadBackend.SharedRefCountForTesting == baselineRefs + 1,
                "GameOverlayController acquires a shared SDL gamepad lease while a game is running");
            launcher.SetLaunchForTesting(launch with { State = GameLaunchState.Ended, Detail = "Ended" });
            await WaitUntilAsync(() => Task.FromResult(SdlGamepadBackend.SharedRefCountForTesting == baselineRefs), TimeSpan.FromSeconds(5));
            Check(SdlGamepadBackend.SharedRefCountForTesting == baselineRefs,
                "GameOverlayController releases its shared SDL gamepad lease once the game exits");

            // 8) External games not launched through LaunchLess still open the overlay while LaunchLess is running
            Check(ExternalGameOverlayDetector.IsKnownGameInstallPath(@"C:\Program Files (x86)\Steam\steamapps\common\Portal 2\portal2.exe")
                && ExternalGameOverlayDetector.IsKnownGameInstallPath(@"D:\XboxGames\Halo Infinite\Content\game.exe")
                && !ExternalGameOverlayDetector.IsKnownGameInstallPath(@"C:\Program Files (x86)\Epic Games\Launcher\Portal\Binaries\Win64\EpicGamesLauncher.exe")
                && ExternalGameOverlayDetector.IsIgnoredExecutable("chrome.exe", @"C:\Program Files\Google\Chrome\Application\chrome.exe")
                && ExternalGameOverlayDetector.IsIgnoredExecutable("steam.exe", @"C:\Program Files (x86)\Steam\steam.exe")
                && !ExternalGameOverlayDetector.IsIgnoredExecutable("portal2.exe", @"C:\Program Files (x86)\Steam\steamapps\common\Portal 2\portal2.exe"),
                "ExternalGameOverlayDetector distinguishes real game paths from browsers and storefront launchers");

            var externalLaunch = new GameLaunchSnapshot(
                "external:4242", 0, 0, "", "External Game", GameLaunchState.Running, DateTimeOffset.UtcNow, "ExternalGame",
                new GameProcessEvidence(4242, 0, @"C:\Games\External\game.exe", gameHwnd, false));
            using var externalController = new GameOverlayController(launcherHost, model, null, new FakeOverlayGamepadBackend(), mixer)
            {
                SkipNativeFocusForTesting = true,
                ReadForegroundWindow = () => currentForeground,
                ReadKeyDown = vk => downKeys.Contains(vk),
                ReadTickCount = () => currentTick,
                ResolveExternalOverlayTargetForTesting = hwnd => hwnd == gameHwnd ? externalLaunch : null
            };
            externalController.Configure(true, GameOverlayShortcut.Default);
            currentForeground = gameHwnd;
            downKeys.Clear();
            currentTick += 16; externalController.PollNowForTesting();
            downKeys.Add(0x11); downKeys.Add(0x12);
            currentTick += 16; externalController.PollNowForTesting();
            downKeys.Clear();
            currentTick += 16; externalController.PollNowForTesting();
            Check(externalController.IsOverlayOpen && externalController.CurrentOverlay?.LaunchId == "external:4242",
                "Ctrl+Alt opens the overlay for an external game not launched through LaunchLess");
            currentForeground = externalController.CurrentOverlay!.Handle;
            downKeys.Clear();
            currentTick += 16; externalController.PollNowForTesting();
            downKeys.Add(0x11); downKeys.Add(0x12);
            currentTick += 16; externalController.PollNowForTesting();
            downKeys.Clear();
            currentTick += 16; externalController.PollNowForTesting();
            Check(!externalController.IsOverlayOpen,
                "Ctrl+Alt closes the overlay cleanly for an external game");
        }
        finally
        {
            controller.Dispose();
            ownedPopup.Close();
            gameWindow.Close();
            launcherHost.Close();
            model.Dispose();
        }
    }

    private sealed class FakeOverlayGamepadBackend : IGamepadBackend
    {
        public string Name => "Fake Gamepad";
        public bool PlayStation { get; set; }
        public bool HasGamepad { get; set; }
        public ControllerSample NextSample { get; set; } = ControllerSample.Empty;
        public Exception? ThrowOnRead { get; set; }

        public HashSet<ControllerAction> Read() => ReadSample().Actions;

        public ControllerSample ReadSample()
        {
            if (ThrowOnRead is { } error) throw error;
            return NextSample;
        }

        public void Dispose() { }
    }

    private sealed class FakeOverlayAudioMixer(float gameVolume, float systemVolume) : IGameOverlayAudioMixer
    {
        public float GameVolume { get; private set; } = gameVolume;
        public bool GameMuted { get; private set; }
        public float SystemVolume { get; private set; } = systemVolume;
        public bool SystemMuted { get; private set; }

        public OverlayAudioMixerSnapshot Read(int gameProcessId) => new(
            new OverlayAudioChannelState(true, GameVolume, GameMuted),
            new OverlayAudioChannelState(true, SystemVolume, SystemMuted),
            "Speakers (Test)");

        public bool SetGameVolume(int gameProcessId, float volume) { GameVolume = Math.Clamp(volume, 0f, 1f); return true; }
        public bool SetGameMute(int gameProcessId, bool muted) { GameMuted = muted; return true; }
        public bool SetSystemVolume(float volume) { SystemVolume = Math.Clamp(volume, 0f, 1f); return true; }
        public bool SetSystemMute(bool muted) { SystemMuted = muted; return true; }
    }
}
