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
using LaunchLess.Desktop.Models.Offers;
using LaunchLess.Desktop.Services.Offers;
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
            await store.SetPreferenceAsync("controller.reducedMotion", "true");
            await store.SetPreferenceAsync(LaunchLess.Desktop.Services.NewsFeedCatalog.PreferenceKey, "");
            var consoleShell = new ConsoleShellWindow(store, paths);
            check(consoleShell.IsConsoleLoading && consoleShell.WindowState == WindowState.Normal,
                "Console starts with a compact loading window.");
            consoleShell.Show();
            using (var startupTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                while (consoleShell.IsConsoleLoading)
                    await Task.Delay(20, startupTimeout.Token);
            check(consoleShell.WindowState == WindowState.FullScreen, "Console switches to fullscreen after preparation.");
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

            // 5. Desktop Parity Dialogs (Settings, BulkEdit, AddGame, SteamLibraryComparison, StartupProfile, PluginPermission, ConfirmDialog, YouTube)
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

            var steamCompare = new SteamLibraryComparisonWindow(store);
            steamCompare.Show();
            steamCompare.Close();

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

            // 6. Storefront SVG / PNG icon loader
            foreach (var storeId in new[] { "Steam", "Epic", "GOG", "BattleNet", "Xbox", "EA", "Ubisoft", "Rockstar", "Itch", "RetroAchievements" })
            {
                var icon = StorefrontIconView.Create(storeId, 20);
                check(icon is global::Avalonia.Controls.Viewbox, $"StorefrontIconView renders vector SVG for {storeId}.");
            }
            var amazonIcon = StorefrontIconView.Create("Amazon", 20);
            check(amazonIcon is global::Avalonia.Controls.Image, "StorefrontIconView renders PNG icon for Amazon Games.");

            // 7. Loc / LocExtension language switching (en-US <-> es-ES)
            var previousLang = LaunchLess.Desktop.Services.LocalizationService.CurrentCode;
            try
            {
                Loc.SetLanguage("es-ES");
                check(Loc.T("UiConnections") == "Conexiones", "Loc.T translates UiConnections to Spanish.");
                check(Loc.T("UiDownloads") == "Descargas", "Loc.T translates UiDownloads to Spanish.");
                Loc.SetLanguage("en-US");
                check(Loc.T("UiConnections") == "Connections", "Loc.T translates UiConnections to English.");
            }
            finally
            {
                Loc.SetLanguage(previousLang);
            }

            // 8. InstallGameWindow per-game DLC checklist
            var dlcs = new[]
            {
                new DownloadableContentItem("dlc-1", "Expansion Pack 1", 256 * 1024 * 1024, IsInstalled: false),
                new DownloadableContentItem("dlc-2", "Soundtrack Pack", 64 * 1024 * 1024, IsInstalled: false)
            };
            var installWin = new InstallGameWindow("Test Game", root.FullName, allowNative: true, supportsDlc: true, availableDlcs: dlcs);
            installWin.Show();
            var (dlcMode, selectedDlcIds) = installWin.GetCurrentDlcSelection();
            check(dlcMode == DownloadDlcSelectionMode.SelectedOnly && selectedDlcIds.Count == 2 && selectedDlcIds.Contains("dlc-1"),
                "InstallGameWindow exposes per-game DLC checklist selection.");
            installWin.Close();

            // 9. OffersWindow independent currency, store filters, and bounded pagination for large catalogs
            var offersWin = new OffersWindow();
            offersWin.Show();
            offersWin.SelectCurrency("EUR");
            offersWin.SelectStoreFilter("steam");
            check(offersWin.SelectedCurrencyCode == "EUR", "OffersWindow selects independent EUR currency.");
            check(offersWin.SelectedStoreFilterKey == "steam", "OffersWindow selects Steam store filter.");
            offersWin.SelectStoreFilter(null);
            var now = DateTimeOffset.UtcNow;
            var syntheticOffers = Enumerable.Range(1, 1200)
                .Select(i => new GameOffer(
                    Provider: "SteamStore",
                    OfferId: $"offer-{i}",
                    Title: $"Synthetic Game {i}",
                    Kind: GameOfferKind.Discount,
                    ProductKind: OfferProductKind.Game,
                    Store: "Steam",
                    CountryCode: "ES",
                    CurrentPrice: new OfferMoney(999, "EUR", 2),
                    OriginalPrice: new OfferMoney(2999, "EUR", 2),
                    DiscountPercent: 67,
                    Url: $"https://store.steampowered.com/app/{i}/",
                    ImageUrl: $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{i}/header.jpg",
                    StartsAtUtc: now.AddDays(-1),
                    EndsAtUtc: now.AddDays(5),
                    Conditions: null,
                    CanonicalGameId: null,
                    SourceName: "Steam",
                    SourceUrl: "https://store.steampowered.com",
                    ObservedAtUtc: now))
                .ToArray();
            var largeFeed = new OfferFeedSnapshot(syntheticOffers, now, IsStale: false, StatusMessage: "1,200 offers cached", CountryCode: "ES");
            offersWin.ApplyTestFeed(largeFeed);
            check(offersWin.PageSize == 50
                && offersWin.TotalFilteredCount == 1200
                && offersWin.TotalPages == 24
                && offersWin.CurrentPage == 1
                && offersWin.CurrentPageItemCount == 50,
                "OffersWindow paginates large catalogs to 50 items per page instead of materializing all 1,200.");
            offersWin.GoToNextPage();
            check(offersWin.CurrentPage == 2 && offersWin.CurrentPageItemCount == 50,
                "OffersWindow advances to page 2 with bounded page slice.");
            offersWin.SetPageSize(20);
            check(offersWin.PageSize == 20 && offersWin.CurrentPage == 1 && offersWin.TotalPages == 60 && offersWin.CurrentPageItemCount == 20,
                "OffersWindow updates page size to 20 and resets cleanly to page 1.");
            var prepared = new AvaloniaCoreServices.OffersPreparedState("ES", largeFeed, Editorial: null, TrackedOffers: [], LoadedAtUtc: now);
            var preloadBatch = AvaloniaCoreServices.CollectInitialOfferArtworkBatch(prepared, catalogPageSize: 50);
            check(preloadBatch.Count == 50,
                "AvaloniaCoreServices.CollectInitialOfferArtworkBatch bounds startup/post-reveal offer artwork preloading to the initial page.");
            offersWin.Close();

            // 10. Startup preload gate, local details disk cache, Steam HTML renderer, playtime format, and UI sound timing
            check(StartupProfileWindow.ShouldShowProfilePicker("true", 2)
                && !StartupProfileWindow.ShouldShowProfilePicker("true", 1)
                && !StartupProfileWindow.ShouldShowProfilePicker("false", 3),
                "StartupProfileWindow.ShouldShowProfilePicker matches Windows multi-profile gate.");
            check(StartupProfileWindow.ShouldShowStartupLoadingWindow("false", 1, launchToTray: false, startConsole: false)
                && !StartupProfileWindow.ShouldShowStartupLoadingWindow("false", 1, launchToTray: true, startConsole: false),
                "StartupProfileWindow.ShouldShowStartupLoadingWindow shows preload screen for desktop launches and skips tray launch.");

            var detailsCache = new LocalDetailsDiskCache(root.FullName);
            detailsCache.SaveDescriptionHtml("12345", "english", "<h2>SCAVENGE</h2><p>Survive and thrive.</p>");
            check(detailsCache.TryGetDescriptionHtml("12345", "english", out var cachedHtml, out var htmlFresh)
                && htmlFresh && cachedHtml.Contains("SCAVENGE", StringComparison.Ordinal),
                "LocalDetailsDiskCache caches and retrieves Steam HTML descriptions.");

            var renderHost = new global::Avalonia.Controls.StackPanel();
            SteamHtmlDescriptionRenderer.Render(renderHost, cachedHtml, null, CancellationToken.None);
            check(renderHost.Children.Count >= 2,
                "SteamHtmlDescriptionRenderer renders Steam HTML headings and paragraphs into native Avalonia controls.");

            check(Game.FormatDuration(166L * 3600 + 12 * 60) == "166 h 12 min",
                "Playtime duration formatting produces '166 h 12 min' (not malformed '1661 h').");
            check(LaunchLess.Desktop.Services.Media.UiSoundTiming.MinimumGap(LaunchLess.Desktop.Services.Media.UiSound.Navigate) == TimeSpan.FromMilliseconds(45)
                && Math.Abs(LaunchLess.Desktop.Services.Media.UiSoundTiming.Gain(LaunchLess.Desktop.Services.Media.UiSound.Navigate) - 0.7) < 0.001,
                "Shared UiSoundTiming enforces 45 ms navigate throttle and 0.7 gain.");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { root.Delete(recursive: true); } catch { }
        }
    }
}
