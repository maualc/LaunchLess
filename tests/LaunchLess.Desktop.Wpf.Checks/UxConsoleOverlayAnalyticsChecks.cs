using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;

internal static partial class Program
{
    private static async Task RunUxConsoleOverlayAnalyticsChecksAsync()
    {
        // 1. LaunchWindowBehaviorPolicy
        Check(LaunchWindowBehaviorPolicy.Parse(null) == LaunchWindowBehavior.Minimize, "LaunchWindowBehavior default is Minimize");
        Check(LaunchWindowBehaviorPolicy.Parse("tray") == LaunchWindowBehavior.HideToTray, "LaunchWindowBehavior parses tray");
        Check(LaunchWindowBehaviorPolicy.Parse("none") == LaunchWindowBehavior.KeepOpen, "LaunchWindowBehavior parses none");
        Check(LaunchWindowBehaviorPolicy.Parse("unknown") == LaunchWindowBehavior.Minimize, "LaunchWindowBehavior unknown falls back to Minimize");
        foreach (var value in Enum.GetValues<LaunchWindowBehavior>())
            Check(LaunchWindowBehaviorPolicy.Parse(LaunchWindowBehaviorPolicy.ToPreferenceValue(value)) == value, $"LaunchWindowBehavior round-trip {value}");

        // 2. CommandPaletteService
        static Game MakePaletteGame(long id, string title, string store, bool installed, long playtimeSeconds, DateTimeOffset? lastPlayedUtc = null, bool hidden = false)
        {
            var target = installed ? @"C:\Games\game.exe" : "";
            var copy = new GameCopy(
                Id: id, GameId: id, Store: store, ExternalId: $"ext-{id}",
                LaunchTarget: target, Arguments: "", WorkingDirectory: installed ? @"C:\Games" : "",
                PlaytimeSeconds: playtimeSeconds, LastPlayedAtUtc: lastPlayedUtc,
                InstallState: installed ? "Installed" : "NotInstalled");
            return new Game(
                Id: id, Title: title, Platform: "Windows",
                ExecutablePath: target, Arguments: "", WorkingDirectory: installed ? @"C:\Games" : "",
                CoverPath: null, Tags: "RPG", IsFavorite: false, IsHidden: hidden,
                PlaytimeSeconds: playtimeSeconds, LastPlayedAtUtc: lastPlayedUtc, Collections: "",
                AvailableCopies: [copy]);
        }

        var games = new List<Game>
        {
            MakePaletteGame(1, "Elden Ring", "Steam", installed: true, playtimeSeconds: 320 * 60, lastPlayedUtc: DateTimeOffset.UtcNow.AddHours(-2)),
            MakePaletteGame(2, "Cyberpunk 2077", "GOG", installed: false, playtimeSeconds: 120 * 60),
            MakePaletteGame(3, "Pokémon Legends", "Manual", installed: true, playtimeSeconds: 45 * 60),
            MakePaletteGame(4, "Hidden Test Game", "Steam", installed: true, playtimeSeconds: 600, hidden: true)
        };
        var actions = new List<CommandPaletteAction>
        {
            new("open-console", "Console Mode", "Switch to fullscreen", "console mando big picture", "Action", () => { }),
            new("go-settings", "Settings", "Open app settings", "settings configuracion ajustes", "Navigation", () => { })
        };

        var emptyResults = CommandPaletteService.Search("", games, actions);
        Check(emptyResults.Count > 0, "CommandPalette empty query returns results");
        Check(emptyResults.All(r => r.Game?.Id != 4), "CommandPalette excludes hidden games");
        Check(emptyResults[0].Game?.Id == 1, "CommandPalette prioritizes recent installed game first");

        var accentMatch = CommandPaletteService.Search("pokemon", games, actions);
        Check(accentMatch.Any(r => r.Game?.Id == 3), "CommandPalette matches titles without diacritics");

        var keywordActionMatch = CommandPaletteService.Search("configuracion", games, actions);
        Check(keywordActionMatch.Any(r => r.Action?.Id == "go-settings"), "CommandPalette matches action keywords");

        var prefixMatch = CommandPaletteService.Search("elden", games, actions);
        Check(prefixMatch.Count > 0 && prefixMatch[0].Game?.Id == 1, "CommandPalette ranks prefix match first");

        // 3. GamepadPowerInfo
        var padNormal = GamepadPowerInfo.FromSdl(1, 75);
        Check(padNormal.State == GamepadPowerState.OnBattery && padNormal.Percent == 75 && padNormal.HasBattery && !padNormal.IsLow, "GamepadPowerInfo normal battery");
        var padLow = GamepadPowerInfo.FromSdl(1, 15);
        Check(padLow.State == GamepadPowerState.OnBattery && padLow.Percent == 15 && padLow.IsLow, "GamepadPowerInfo low battery threshold");
        var padCharging = GamepadPowerInfo.FromSdl(3, 52);
        Check(padCharging.State == GamepadPowerState.Charging && padCharging.Percent == 52 && padCharging.IsCharging && !padCharging.IsLow, "GamepadPowerInfo charging state");
        var padCharged = GamepadPowerInfo.FromSdl(4, 150);
        Check(padCharged.State == GamepadPowerState.Charged && padCharged.Percent == 100 && padCharged.ShortLabel.Contains("⚡"), "GamepadPowerInfo normalizes out-of-range charged percent to 100 with lightning icon");
        var padNoBat = GamepadPowerInfo.FromSdl(2, -1);
        Check(padNoBat.State == GamepadPowerState.NoBattery && !padNoBat.HasBattery && padNoBat.OverlayLabel == "⚡", "GamepadPowerInfo wired/no battery exposes lightning icon for overlay");
        Check(!string.IsNullOrWhiteSpace(padNormal.ShortLabel) && padNormal.ShortLabel.Contains("75%"), "GamepadPowerInfo ShortLabel includes percentage");
        Check(!string.IsNullOrWhiteSpace(padCharging.AccessibleLabel), "GamepadPowerInfo AccessibleLabel non-empty");

        // 4. DisplayProfileService
        Check(DisplayProfileService.ConsoleMonitorPreferenceKey == "controller.monitor", "ConsoleMonitorPreferenceKey matches existing controller.monitor key");
        foreach (var mode in Enum.GetValues<AutoHdrMode>())
            Check(DisplayProfileService.ParseAutoHdrMode(DisplayProfileService.ToPreferenceValue(mode)) == mode, $"AutoHdrMode round-trip {mode}");
        Check(!DisplayProfileService.ShouldEnableForConsole(AutoHdrMode.Off) && !DisplayProfileService.ShouldEnableForGames(AutoHdrMode.Off), "AutoHdrMode.Off disables both");
        Check(DisplayProfileService.ShouldEnableForConsole(AutoHdrMode.ConsoleOnly) && !DisplayProfileService.ShouldEnableForGames(AutoHdrMode.ConsoleOnly), "AutoHdrMode.ConsoleOnly");
        Check(!DisplayProfileService.ShouldEnableForConsole(AutoHdrMode.GamesOnly) && DisplayProfileService.ShouldEnableForGames(AutoHdrMode.GamesOnly), "AutoHdrMode.GamesOnly");
        Check(DisplayProfileService.ShouldEnableForConsole(AutoHdrMode.Both) && DisplayProfileService.ShouldEnableForGames(AutoHdrMode.Both), "AutoHdrMode.Both");
        var monitors = DisplayProfileService.GetMonitors();
        Check(monitors.Count >= 1, "DisplayProfileService detects at least one monitor");
        var fallbackScreen = DisplayProfileService.ResolveTargetScreen("NON_EXISTENT_DISPLAY_999");
        Check(fallbackScreen is not null, "DisplayProfileService falls back cleanly for missing display");

        // 5. PerformanceHudSettings & PerformanceTelemetryService
        foreach (var pos in Enum.GetValues<PerformanceHudPosition>())
            Check(PerformanceHudSettings.ParsePosition(PerformanceHudSettings.ToPreferenceValue(pos)) == pos, $"PerformanceHudPosition round-trip {pos}");
        foreach (var det in Enum.GetValues<PerformanceHudDetail>())
            Check(PerformanceHudSettings.ParseDetail(PerformanceHudSettings.ToPreferenceValue(det)) == det, $"PerformanceHudDetail round-trip {det}");

        var syntheticSnapshot = new PerformanceTelemetrySnapshot(
            CompositionFps: 60,
            FrameTimeMs: 16.6,
            CpuUsagePercent: 28,
            MemoryUsedGb: 12.4,
            MemoryTotalGb: 32.0,
            MemoryLoadPercent: 39,
            SystemBattery: new SystemBatteryInfo(true, 82, false, false, -1),
            GamepadBattery: padNormal,
            SessionElapsed: TimeSpan.FromMinutes(47),
            LocalTime: new DateTime(2026, 6, 15, 21, 30, 0));
        var compactLine = syntheticSnapshot.FormatCompactLine();
        Check(compactLine.Contains("60 FPS") && compactLine.Contains("CPU 28%") && compactLine.Contains("RAM 12.4 GB") && compactLine.Contains("PC 82%"), "PerformanceTelemetrySnapshot compact line formats metrics");
        var fullLine = syntheticSnapshot.FormatFullSecondaryLine();
        Check(fullLine.Contains("16.6 ms") && fullLine.Contains("47:00") && fullLine.Contains("75%"), "PerformanceTelemetrySnapshot full secondary line formats details");

        var telemetry = new PerformanceTelemetryService();
        var liveSample = telemetry.Sample(TimeSpan.FromMinutes(5), padNormal);
        Check(liveSample.CpuUsagePercent >= 0 && liveSample.MemoryTotalGb > 0 && liveSample.SessionElapsed >= TimeSpan.Zero, "PerformanceTelemetryService.Sample returns valid readings");

        // 6. ProfileAnalyticsService (Streaks, 52-week Heatmap, Year in Review)
        var utc = TimeZoneInfo.Utc;
        var today = new DateOnly(2026, 5, 20);
        static ProfileSessionRecord MakeSession(long gameId, string title, string provider, string tags, DateTimeOffset startUtc, long minutes)
            => new(gameId, title, provider, tags, startUtc, startUtc.AddMinutes(minutes), minutes * 60);

        var sessions = new List<ProfileSessionRecord>
        {
            // Historical longest streak in March 2026: 4 consecutive days (Mar 10..13)
            MakeSession(1, "Elden Ring", "Steam", "RPG, Action", new DateTimeOffset(2026, 3, 10, 19, 0, 0, TimeSpan.Zero), 90),
            MakeSession(1, "Elden Ring", "Steam", "RPG, Action", new DateTimeOffset(2026, 3, 11, 19, 0, 0, TimeSpan.Zero), 60),
            MakeSession(2, "Hades", "Epic", "Roguelike, Action", new DateTimeOffset(2026, 3, 12, 20, 0, 0, TimeSpan.Zero), 120),
            MakeSession(2, "Hades", "Epic", "Roguelike, Action", new DateTimeOffset(2026, 3, 13, 20, 0, 0, TimeSpan.Zero), 45),
            // Current active streak ending today: May 18, 19, 20 (3 consecutive days)
            MakeSession(1, "Elden Ring", "Steam", "RPG, Action", new DateTimeOffset(2026, 5, 18, 18, 0, 0, TimeSpan.Zero), 30),
            MakeSession(3, "Celeste", "GOG", "Platformer", new DateTimeOffset(2026, 5, 19, 18, 0, 0, TimeSpan.Zero), 150),
            MakeSession(1, "Elden Ring", "Steam", "RPG, Action", new DateTimeOffset(2026, 5, 20, 18, 0, 0, TimeSpan.Zero), 40),
            // Previous year session (2025)
            MakeSession(4, "Hollow Knight", "Steam", "Metroidvania", new DateTimeOffset(2025, 11, 5, 21, 0, 0, TimeSpan.Zero), 200)
        };

        var streaks = ProfileAnalyticsService.ComputeStreaks(sessions, today, utc);
        Check(streaks.CurrentStreakDays == 3, "ComputeStreaks counts active streak ending today");
        Check(streaks.LongestStreakDays == 4, "ComputeStreaks finds historical longest streak");
        Check(streaks.TotalActiveDays == 8, "ComputeStreaks counts total active days");
        Check(!string.IsNullOrWhiteSpace(streaks.BusiestWeekdayLabel) && streaks.BusiestWeekdayLabel != "—", "ComputeStreaks identifies busiest weekday");

        var yesterdayStreak = ProfileAnalyticsService.ComputeStreaks(
            sessions.Where(s => DateOnly.FromDateTime(s.StartedAtUtc.UtcDateTime) != today).ToList(), today, utc);
        Check(yesterdayStreak.CurrentStreakDays == 2, "ComputeStreaks keeps streak alive if last played yesterday");

        var brokenStreak = ProfileAnalyticsService.ComputeStreaks(sessions, today.AddDays(3), utc);
        Check(brokenStreak.CurrentStreakDays == 0 && brokenStreak.LongestStreakDays == 4, "ComputeStreaks resets current streak after 2+ idle days");

        var heatmap = ProfileAnalyticsService.BuildHeatmap(sessions, today, zone: utc, weekCount: 52);
        Check(heatmap.Weeks.Count == 52, "Heatmap builds 52 weeks");
        Check(heatmap.Weeks.All(w => w.Days.Count == 7), "Every heatmap week has 7 days");
        Check(heatmap.ActiveDaysInWindow == 8, "Heatmap counts all active days inside 52-week window");
        Check(heatmap.TotalSecondsInWindow == (90 + 60 + 120 + 45 + 30 + 150 + 40 + 200) * 60, "Heatmap sums window seconds");
        Check(heatmap.Weeks.SelectMany(w => w.Days).Any(d => d.Level == 4), "Heatmap assigns max intensity level 4");

        var review2026 = ProfileAnalyticsService.BuildYearInReview(sessions, 2026, utc);
        Check(review2026.Year == 2026 && review2026.HasData, "YearInReview filters 2026 data");
        Check(review2026.AvailableYears.Contains(2026) && review2026.AvailableYears.Contains(2025), "YearInReview lists available years");
        Check(review2026.SessionCount == 7 && review2026.DistinctGamesCount == 3, "YearInReview counts 2026 sessions and distinct games");
        Check(review2026.TotalSeconds == 535 * 60, "YearInReview sums 2026 seconds");
        Check(review2026.TopGames.Count == 3 && review2026.TopGames[0].Title == "Elden Ring", "YearInReview ranks top games");
        Check(review2026.FavoriteStoreLabel == "Steam", "YearInReview identifies favorite store");
        Check(review2026.FavoriteTagLabel == "Action", "YearInReview identifies favorite genre/tag");
        Check(review2026.LongestSessionGameTitle == "Celeste" && review2026.LongestSessionSeconds == 150 * 60, "YearInReview identifies longest session");
        var shareText = review2026.FormatShareableSummary("PlayerOne");
        Check(shareText.Contains("2026") && shareText.Contains("Elden Ring") && shareText.Contains("PlayerOne"), "YearInReview shareable summary contains profile, year and top game");

        // 7. LibraryStore.GetAllProfileSessionsAsync SQLite round-trip
        using (var library = new TemporaryLibrary())
        {
            await library.Store.InitializeAsync();
            await library.Store.SaveGameAsync(new("Portal 2", "Windows", SessionFixtureExecutable, "", AppContext.BaseDirectory, null, "Puzzle, Co-op", ""));
            var savedGame = (await library.Store.GetGamesAsync("Portal 2", "all", "Todas las colecciones")).Single();
            await library.SqlAsync($"""
                INSERT INTO PlaySessions(GameId, GameCopyId, StartedAtUtc, EndedAtUtc, DurationSeconds, State, Provider, ProviderAccountExternalId, LibraryIdentity, ProfileId)
                VALUES({savedGame.Id}, NULL, '2026-04-01T14:00:00.0000000+00:00', '2026-04-01T15:15:00.0000000+00:00', 4500, 'Finished', 'Steam', NULL, '', (SELECT Id FROM LocalProfiles LIMIT 1));
                """);
            var storedSessions = await library.Store.GetAllProfileSessionsAsync();
            Check(storedSessions.Count == 1
                && storedSessions[0].GameTitle == "Portal 2"
                && storedSessions[0].Provider == "Steam"
                && storedSessions[0].DurationSeconds == 4500
                && storedSessions[0].Tags.Contains("Puzzle"),
                "LibraryStore.GetAllProfileSessionsAsync reads sessions with game title, provider and tags");

            // SettingsResetService includes all 6 new default keys
            await new SettingsResetService(library.Store).ResetAsync();
            Check(await library.Store.GetPreferenceAsync(LaunchWindowBehaviorPolicy.PreferenceKey) == "minimize", "SettingsReset restores launch.windowBehavior");
            Check(await library.Store.GetPreferenceAsync(DisplayProfileService.ConsoleMonitorPreferenceKey) == DisplayProfileService.AutoMonitorValue, "SettingsReset restores controller.monitor");
            Check(await library.Store.GetPreferenceAsync(DisplayProfileService.AutoHdrPreferenceKey) == "off", "SettingsReset restores launch.autoHdrMode");
            Check(await library.Store.GetPreferenceAsync(PerformanceHudSettings.EnabledPreferenceKey) == "false", "SettingsReset restores overlay.hud.enabled");
            Check(await library.Store.GetPreferenceAsync(PerformanceHudSettings.PositionPreferenceKey) == "topRight", "SettingsReset restores overlay.hud.position");
            Check(await library.Store.GetPreferenceAsync(PerformanceHudSettings.DetailPreferenceKey) == "compact", "SettingsReset restores overlay.hud.detail");
        }

        // 8. Localization coverage for new keys in EN & ES
        var previousLanguage = LocalizationService.CurrentCode;
        var providerCulture = LocalizationService.ProviderCulture;
        try
        {
            string[] newKeys =
            [
                "CommandPalettePlaceholder", "LaunchWindowBehaviorLabel", "AutoHdrModeLabel",
                "ConsoleDisplayMonitorLabel", "QuickDevice", "ConsoleConnectionsTitle",
                "PerformanceHudEnable", "ProfileStreaksHeatmapTitle", "YearInReviewTitle",
                "YearInReviewCopyButton", "ProfileStreakDaysLong"
            ];
            foreach (var lang in new[] { "en-US", "es-ES" })
            {
                LocalizationService.SetLanguage(lang, providerCulture);
                foreach (var key in newKeys)
                {
                    var text = LocalizationService.TranslateKey(key);
                    Check(!string.IsNullOrWhiteSpace(text) && text != key, $"Key '{key}' localized in {lang}");
                }
            }
        }
        finally
        {
            LocalizationService.SetLanguage(previousLanguage, providerCulture);
        }
    }
}
