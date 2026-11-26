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
using LauncherLess.Desktop;
using LauncherLess.Desktop.Models;
using LauncherLess.Desktop.Models.Friends;
using LauncherLess.Desktop.Presentation;
using LauncherLess.Desktop.Services;
using LauncherLess.Desktop.Services.Friends;
using LauncherLess.Desktop.ViewModels;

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
        GameOverlayWindow CreateOverlay() => new(launch, game, defaultShortcut, layout, friends,
            model.ReadOverlayAchievementsAsync, () =>
            {
                browserCreations++;
                return new DesktopBrowserView(library.DatabasePath, inGameOverlay: true) { DeferWebViewInitializationForTesting = true };
            }, () => returned = true);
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
                && overlay.FriendsCategory.IsChecked == false && overlay.BrowserCategory.IsChecked == false
                && browserCreations == 0 && overlay.OverviewPanel.ActualWidth <= 300,
                "The compact overview opens by default and the browser starts only on demand");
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

            overlay.Close();
            overlay = CreateOverlay();
            overlay.FitToGame();
            overlay.Show();
            overlay.FitToGame(force: true);
            overlay.UpdateLayout();
            Check(Math.Abs(Canvas.GetLeft(overlay.OverviewPanel) - 100) < 1
                && Math.Abs(Canvas.GetTop(overlay.OverviewPanel) - 60) < 1
                && overlay.AchievementsCategory.IsChecked == true && !overlay.ShowsFriends,
                "Panel positions and visibility survive reopening during the same launch");
            var restoredBrowser = (DesktopBrowserView)overlay.BrowserPanel.Content;
            await WaitUntilAsync(() => Task.FromResult(restoredBrowser.ActiveTabUrl == search), TimeSpan.FromSeconds(5));
            Check(overlay.BrowserPanel.IsVisible && browser.TabCount == 0 && browserCreations == 2,
                "Closing the overlay disposes the browser and reopening it restores the page");

            gameWindow.Width = 470;
            gameWindow.Height = 320;
            overlay.FitToGame();
            overlay.UpdateLayout();
            Check(new[] { overlay.OverviewPanel, overlay.AchievementsPanel, overlay.BrowserPanel }.All(panel =>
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
    }
}
