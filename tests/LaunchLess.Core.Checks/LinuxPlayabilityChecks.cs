using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static async Task RunLinuxPlayabilityChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "LaunchLess.LinuxPlayabilityChecks." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var cacheDir = Path.Combine(tempRoot, "Cache");
        Directory.CreateDirectory(cacheDir);
        var dbPath = Path.Combine(tempRoot, "library.db");

        try
        {
            // Seed AreWeAntiCheatYet disk cache with fresh timestamp so no network call is needed.
            var antiCheatJson = """
            [
              {
                "name": "Valorant",
                "status": "Denied",
                "anticheats": ["Vanguard"],
                "storeIds": {}
              },
              {
                "name": "Fortnite",
                "status": "Denied",
                "anticheats": ["BattlEye", "Easy Anti-Cheat"],
                "storeIds": { "epic": "fn-epic-id" }
              },
              {
                "name": "Apex Legends",
                "status": "Broken",
                "anticheats": ["Easy Anti-Cheat"],
                "storeIds": { "steam": "1172470" }
              },
              {
                "name": "Halo: The Master Chief Collection",
                "status": "Supported",
                "anticheats": ["Easy Anti-Cheat"],
                "storeIds": { "steam": "976730" }
              }
            ]
            """;
            await File.WriteAllTextAsync(Path.Combine(cacheDir, "areweanticheatyet-games.json"), antiCheatJson);

            // Seed SQLite linux-playability.db with sample ProtonDB + Steam Deck entries.
            var playabilityDbPath = Path.Combine(cacheDir, "linux-playability.db");
            await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = playabilityDbPath }.ToString()))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS SteamAppCompat (
                        SteamAppId TEXT PRIMARY KEY,
                        ProtonDbTier TEXT NULL,
                        SteamDeckCategory INTEGER NULL,
                        CheckedAtUtc TEXT NOT NULL
                    );
                    """;
                await cmd.ExecuteNonQueryAsync();

                var now = DateTimeOffset.UtcNow.ToString("O");
                var seedRows = new (string AppId, string? Tier, int? Deck)[]
                {
                    ("1001", "native", 3),
                    ("1002", "gold", 1),     // ProtonDB Gold overrides Steam Deck Unsupported
                    ("1003", "bronze", 2),   // Tinker
                    ("1004", "borked", 1),   // Unsupported
                    ("1005", null, 1),       // Deck Unsupported only
                    ("1006", null, 3)        // Deck Verified only
                };
                foreach (var (appId, tier, deck) in seedRows)
                {
                    await using var ins = conn.CreateCommand();
                    ins.CommandText = """
                        INSERT INTO SteamAppCompat (SteamAppId, ProtonDbTier, SteamDeckCategory, CheckedAtUtc)
                        VALUES ($id, $tier, $deck, $checked);
                        """;
                    ins.Parameters.AddWithValue("$id", appId);
                    ins.Parameters.AddWithValue("$tier", (object?)tier ?? DBNull.Value);
                    ins.Parameters.AddWithValue("$deck", (object?)deck ?? DBNull.Value);
                    ins.Parameters.AddWithValue("$checked", now);
                    await ins.ExecuteNonQueryAsync();
                }
            }

            var store = new LibraryStore(dbPath);
            await store.InitializeAsync();

            using var service = new LinuxPlayabilityService(store, cacheDir);
            await service.InitializeAsync();

            static Game MakeGame(long id, string title, string platform, params GameCopy[] copies) =>
                new(id, title, platform, "", "", "", null, "", false, false, 0, null, "", copies);

            var emulatedGame = MakeGame(1, "Super Mario World", "Emulador",
                new GameCopy(1, 1, "Emulador", "/roms/smw.sfc", "/usr/bin/retroarch", "", "", 0, null, InstallState: "Installed"));
            var xboxOnlyGame = MakeGame(2, "Forza Horizon 5", "Xbox",
                new GameCopy(2, 2, "Xbox", "ms-fh5", "", "", "", 0, null));
            var xboxPlusSteamGame = MakeGame(3, "Hades", "Steam",
                new GameCopy(3, 3, "Xbox", "ms-hades", "", "", "", 0, null),
                new GameCopy(4, 3, "Steam", "999999", "", "", "", 0, null));
            var nativeSteam = MakeGame(4, "Celeste", "Steam",
                new GameCopy(5, 4, "Steam", "1001", "", "", "", 0, null));
            var goldOverridesDeck = MakeGame(5, "Gold Over Deck", "Steam",
                new GameCopy(6, 5, "Steam", "1002", "", "", "", 0, null));
            var bronzeTinker = MakeGame(6, "Bronze Game", "Steam",
                new GameCopy(7, 6, "Steam", "1003", "", "", "", 0, null));
            var borkedSteam = MakeGame(7, "Borked Game", "Steam",
                new GameCopy(8, 7, "Steam", "1004", "", "", "", 0, null));
            var deckUnsupported = MakeGame(8, "Deck Unsupported", "Steam",
                new GameCopy(9, 8, "Steam", "1005", "", "", "", 0, null));
            var deckVerified = MakeGame(9, "Deck Verified", "Steam",
                new GameCopy(10, 9, "Steam", "1006", "", "", "", 0, null));
            var epicAntiCheat = MakeGame(10, "Fortnite", "Epic",
                new GameCopy(11, 10, "Epic", "fn-epic-id", "", "", "", 0, null));
            var titleAntiCheat = MakeGame(11, "Valorant", "Equipo",
                new GameCopy(12, 11, "Equipo", "val", "C:\\Riot\\VALORANT.exe", "", "", 0, null));
            var steamBrokenAc = MakeGame(12, "Apex Legends", "Steam",
                new GameCopy(13, 12, "Steam", "1172470", "", "", "", 0, null));
            var steamSupportedAc = MakeGame(13, "Halo: The Master Chief Collection", "Steam",
                new GameCopy(14, 13, "Steam", "976730", "", "", "", 0, null));
            var unverifiedIndie = MakeGame(14, "Small Indie Game", "GOG",
                new GameCopy(15, 14, "GOG", "gog-123", "", "", "", 0, null));

            Check(service.Evaluate(emulatedGame).Status == LinuxPlayabilityStatus.Native, "Emulated ROM should be Native.");
            Check(service.Evaluate(xboxOnlyGame).Status == LinuxPlayabilityStatus.Unsupported, "Xbox-only game should be Unsupported on Linux.");
            Check(service.Evaluate(xboxPlusSteamGame).Status == LinuxPlayabilityStatus.Unknown, "Game with Xbox + Steam copy should not be blocked as Xbox-only.");
            Check(service.Evaluate(nativeSteam).Status == LinuxPlayabilityStatus.Native, "ProtonDB native should map to Native.");
            Check(service.Evaluate(goldOverridesDeck).Status == LinuxPlayabilityStatus.Playable, "ProtonDB gold should override Steam Deck Unsupported.");
            Check(service.Evaluate(bronzeTinker).Status == LinuxPlayabilityStatus.Tinker, "ProtonDB bronze should map to Tinker.");
            Check(service.Evaluate(borkedSteam).Status == LinuxPlayabilityStatus.Unsupported, "ProtonDB borked should map to Unsupported.");
            Check(service.Evaluate(deckUnsupported).Status == LinuxPlayabilityStatus.Unsupported, "Steam Deck Unsupported without ProtonDB should map to Unsupported.");
            Check(service.Evaluate(deckVerified).Status == LinuxPlayabilityStatus.Playable, "Steam Deck Verified should map to Playable.");
            Check(service.Evaluate(epicAntiCheat).Status == LinuxPlayabilityStatus.Unsupported, "AreWeAntiCheatYet Denied Epic ID should map to Unsupported.");
            Check(service.Evaluate(titleAntiCheat).Status == LinuxPlayabilityStatus.Unsupported, "AreWeAntiCheatYet Denied title should map to Unsupported.");
            Check(service.Evaluate(steamBrokenAc).Status == LinuxPlayabilityStatus.Unsupported, "AreWeAntiCheatYet Broken Steam ID should map to Unsupported.");
            Check(service.Evaluate(steamSupportedAc).Status == LinuxPlayabilityStatus.Playable, "AreWeAntiCheatYet Supported should map to Playable.");
            Check(service.Evaluate(unverifiedIndie).Status == LinuxPlayabilityStatus.Unknown, "Unreported GOG indie game should map to Unknown.");

            // Check filter mode semantics: default PlayableOnLinux includes Native, Playable, Tinker (Bronze), and Unknown; excludes Unsupported.
            var allGames = new[]
            {
                emulatedGame, xboxOnlyGame, xboxPlusSteamGame, nativeSteam, goldOverridesDeck,
                bronzeTinker, borkedSteam, deckUnsupported, deckVerified, epicAntiCheat,
                titleAntiCheat, steamBrokenAc, steamSupportedAc, unverifiedIndie
            };

            var playablePreset = new LibraryFilterPreset("linux-playable", "Playable on Linux", LinuxPlayability: LinuxPlayabilityFilterMode.PlayableOnLinux);
            var confirmedPreset = new LibraryFilterPreset("linux-confirmed", "Confirmed only", LinuxPlayability: LinuxPlayabilityFilterMode.ConfirmedPlayableOnly);
            var nativePreset = new LibraryFilterPreset("linux-native", "Native only", LinuxPlayability: LinuxPlayabilityFilterMode.NativeOrEmulatedOnly);
            var unsupportedPreset = new LibraryFilterPreset("linux-unsupported", "Unsupported only", LinuxPlayability: LinuxPlayabilityFilterMode.UnsupportedOnly);

            var evalPlayable = LibraryFilterEngine.EvaluateAll(
                allGames,
                [playablePreset, confirmedPreset, nativePreset, unsupportedPreset],
                playablePreset,
                matchesLinuxPlayability: (g, mode) => service.Evaluate(g).MatchesFilter(mode));

            // 14 games total: 6 Unsupported (xboxOnly, borked, deckUnsupported, epicAntiCheat, titleAntiCheat, steamBrokenAc), 2 Unknown (xboxPlusSteam, unverifiedIndie), 6 Confirmed (emulated, native, gold, bronze, deckVerified, steamSupportedAc)
            Check(evalPlayable.FilteredGames.Count == 8, $"PlayableOnLinux should return 8 games (including Unknown + Bronze), got {evalPlayable.FilteredGames.Count}.");
            Check(evalPlayable.CountsByPresetId["linux-confirmed"] == 6, $"ConfirmedPlayableOnly should count 6 games, got {evalPlayable.CountsByPresetId["linux-confirmed"]}.");
            Check(evalPlayable.CountsByPresetId["linux-native"] == 2, $"NativeOrEmulatedOnly should count 2 games, got {evalPlayable.CountsByPresetId["linux-native"]}.");
            Check(evalPlayable.CountsByPresetId["linux-unsupported"] == 6, $"UnsupportedOnly should count 6 games, got {evalPlayable.CountsByPresetId["linux-unsupported"]}.");

            // Check manual overrides & persistence across service restart
            await service.SetOverrideAsync(borkedSteam.Id, LinuxPlayabilityStatus.Playable);
            var overriddenReport = service.Evaluate(borkedSteam);
            Check(overriddenReport.Status == LinuxPlayabilityStatus.Playable && overriddenReport.IsUserOverride, "Manual Playable override should take precedence.");

            using (var reloadedService = new LinuxPlayabilityService(store, cacheDir))
            {
                await reloadedService.InitializeAsync();
                var persisted = reloadedService.Evaluate(borkedSteam);
                Check(persisted.Status == LinuxPlayabilityStatus.Playable && persisted.IsUserOverride, "Manual override should persist in LibraryStore.");
            }

            await service.SetOverrideAsync(borkedSteam.Id, null);
            Check(service.Evaluate(borkedSteam).Status == LinuxPlayabilityStatus.Unsupported, "Clearing override should restore automatic ProtonDB Borked result.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
