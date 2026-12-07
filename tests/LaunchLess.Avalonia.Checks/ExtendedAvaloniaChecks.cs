using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using LaunchLess.App.Avalonia;
using LaunchLess.App.Avalonia.ConsoleMode;
using LaunchLess.App.Avalonia.Controls;
using LaunchLess.App.Avalonia.Overlay;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux;

namespace LaunchLess.Avalonia.Checks;

[SupportedOSPlatform("linux")]
internal static class ExtendedAvaloniaChecks
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        var root = Directory.CreateTempSubdirectory("launchless-avalonia-ext-");
        try
        {
            var paths = XdgPlatformPaths.Resolve();
            var store = new LibraryStore(Path.Combine(root.FullName, "library.db"));
            await store.InitializeAsync();
            var exe = Path.Combine(root.FullName, "celeste");
            File.WriteAllText(exe, "#!/bin/sh\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var gameId = await store.SaveGameAsync(new GameDraft("Celeste", "PC", exe, "", root.FullName, null, "Platformer", ""));
            var games = await store.GetGamesAsync("", "all", LibraryStore.AllCollectionsId);
            check(games.Count == 1, "Test library must contain seeded game.");

            // 1. JustifiedCoverPanel layout
            var coverPanel = new JustifiedCoverPanel { TargetRowHeight = 200, ItemWidth = 150, ItemSpacing = 10 };
            coverPanel.Children.Add(new Border { Width = 150, Height = 200 });
            coverPanel.Children.Add(new Border { Width = 150, Height = 200 });
            coverPanel.Measure(new Size(640, 800));
            coverPanel.Arrange(new Rect(0, 0, 640, 800));
            check(coverPanel.DesiredSize.Height >= 200, "JustifiedCoverPanel must measure non-zero row height.");

            // 2. LocExtension
            check(!string.IsNullOrWhiteSpace(Loc.T("NonExistentKey", "Fallback Label"))
                && Loc.T("NonExistentKey", "Fallback Label") == "Fallback Label",
                "Loc.T must return fallback when key is not in resource table.");

            // 3. ConsoleShellWindow + SurpriseWheel + ConsoleIdleScreen + GameLaunchScene + VirtualPointer
            var consoleShell = new ConsoleShellWindow(store, paths);
            consoleShell.Show();
            await consoleShell.ReloadLibraryAsync();
            check(consoleShell.ActiveSection == ConsoleShellWindow.ConsoleSection.Home, "ConsoleShellWindow must start on Home.");
            consoleShell.HandleGamepad(GamepadNavigationAction.NextTab);
            check(consoleShell.ActiveSection == ConsoleShellWindow.ConsoleSection.Library, "RB (NextTab) must advance Console section.");
            consoleShell.HandleGamepad(GamepadNavigationAction.NextTab);
            check(consoleShell.ActiveSection == ConsoleShellWindow.ConsoleSection.GamePage, "Second NextTab must reach GamePage.");
            consoleShell.UpdateGlyphFamily(GamepadGlyphFamily.PlayStation);
            consoleShell.ShowGameLaunchScene("Celeste", "Preparing Proton…");
            check(consoleShell.IsLaunchSceneActive, "GameLaunchScene must become visible.");
            consoleShell.HideGameLaunchScene();
            consoleShell.TriggerIdleScreen();
            check(consoleShell.IsIdleActive, "ConsoleIdleScreen must become visible when triggered.");
            consoleShell.HandleGamepad(GamepadNavigationAction.Play);
            check(!consoleShell.IsIdleActive, "Any gamepad input must dismiss ConsoleIdleScreen.");
            consoleShell.MoveVirtualPointer(0.8f, 0.5f);
            consoleShell.ApplyAccessibility(new ConsoleAccessibilitySettings(1.15, HighContrast: true, ReducedMotion: true));
            check(consoleShell.Accessibility is { HighContrast: true, ReducedMotion: true }, "ConsoleShellWindow must apply ConsoleAccessibilitySettings.");
            consoleShell.HandleGamepad(GamepadNavigationAction.NextTab);
            check(consoleShell.ActiveSection == ConsoleShellWindow.ConsoleSection.Trophies, "NextTab from GamePage must reach Trophies.");
            for (var s = 0; s < 6; s++) consoleShell.HandleGamepad(GamepadNavigationAction.NextTab);
            check(consoleShell.ActiveSection == ConsoleShellWindow.ConsoleSection.Settings, "NextTab must navigate cleanly through Offers, Downloads, Connections, Captures, Profile, and Settings.");
            consoleShell.Close();

            // 4. GameOverlayWindow (tabs + gamepad navigation + close)
            var launcher = new LinuxGameLauncher();
            var quickControls = new LinuxQuickControls(launcher);
            var overlay = new GameOverlayWindow(store, quickControls, games[0]);
            overlay.Show();
            overlay.HandleGamepad(GamepadNavigationAction.NextTab);
            check(overlay.ActiveTabIndex == 1, "GameOverlayWindow NextTab must switch to Notes & Checklists tab.");
            overlay.HandleGamepad(GamepadNavigationAction.NextTab);
            check(overlay.ActiveTabIndex == 2, "GameOverlayWindow second NextTab must switch to Achievements tab.");
            overlay.HandleGamepad(GamepadNavigationAction.Overlay);

            // 5. Desktop Parity Dialogs (Settings, BulkEdit, AddGame, FriendsAndAchievements, StartupProfile, PluginPermission, ConfirmDialog, YouTube)
            var compat = new LinuxGameCompatibility(paths.DataDirectory, new LinuxSteamInstallation(paths), launcher);
            var settings = new SettingsWindow(store, paths, compat);
            settings.Show();
            settings.Close();

            var bulk = new BulkEditWindow(store, games);
            bulk.Show();
            bulk.Close();

            var addGame = new AddGameWindow(store, paths);
            addGame.Show();
            addGame.Close();

            var friends = new FriendsAndAchievementsWindow(store);
            friends.Show();
            friends.Close();

            var profiles = new StartupProfileWindow([new LocalProfileInfo("default", "Player 1", null, DateTimeOffset.UtcNow)], "default");
            profiles.Show();
            profiles.HandleGamepad(GamepadNavigationAction.Back);

            var permDialog = new PluginPermissionDialog("Sample", "sample.id", ["network"]);
            permDialog.Show();
            permDialog.Close();

            var confirm = new ConfirmDialog("Test", "Proceed?");
            confirm.Show();
            confirm.HandleGamepad(GamepadNavigationAction.Back);

            var yt = new YouTubeSearchWindow("dQw4w9WgXcQ");
            yt.Show();
            yt.Close();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { root.Delete(recursive: true); } catch { }
        }
    }
}
