using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Achievements;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Achievements;
using LaunchLess.Desktop.Services.Emulation;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

internal static partial class Program
{
    private static async Task RunRomEmulationChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-rom-emulation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbPath = Path.Combine(tempRoot, "library.db");
            var store = new LibraryStore(dbPath);
            await store.InitializeAsync();

            // 1. Title cleaner checks
            var (clean1, group1, disc1) = RomTitleCleaner.ParseFileName(@"C:\Roms\Super Mario World (USA) [!].sfc");
            Check(clean1 == "Super Mario World", $"Clean title expected 'Super Mario World', got '{clean1}'");
            Check(disc1 is null && group1 == "supermarioworld", "Single-cartridge group key parsed");

            var (clean2, group2, disc2) = RomTitleCleaner.ParseFileName(@"C:\Roms\Final Fantasy VII (USA) (Disc 2).cue");
            Check(clean2 == "Final Fantasy VII", $"Multi-disc clean title expected 'Final Fantasy VII', got '{clean2}'");
            Check(disc2 == 2 && group2 == "finalfantasyvii", "Multi-disc number and group parsed");

            var (clean3, _, _) = RomTitleCleaner.ParseFileName(@"C:\Roms\Matrix, The (Europe) (En,Fr,Es).iso");
            Check(clean3 == "The Matrix", $"Trailing article reordered: got '{clean3}'");

            // 2. rcheevos-compatible hashing checks
            var hasher = new RomHashCalculator();
            var hashDir = Path.Combine(tempRoot, "hash-fixtures");
            Directory.CreateDirectory(hashDir);

            // 2a. NES iNES 16-byte header stripping
            var nesPayload = Enumerable.Range(0, 4096).Select(i => (byte)(i * 31 & 0xFF)).ToArray();
            var expectedNesMd5 = Convert.ToHexString(MD5.HashData(nesPayload)).ToLowerInvariant();
            var nesHeader = new byte[16];
            nesHeader[0] = 0x4E; nesHeader[1] = 0x45; nesHeader[2] = 0x53; nesHeader[3] = 0x1A; // NES\x1A
            var nesHeaderedPath = Path.Combine(hashDir, "mario.nes");
            var nesRawPath = Path.Combine(hashDir, "mario-raw.nes");
            await File.WriteAllBytesAsync(nesHeaderedPath, [.. nesHeader, .. nesPayload]);
            await File.WriteAllBytesAsync(nesRawPath, nesPayload);

            var nesHeaderedHash = await hasher.ComputeHashAsync(nesHeaderedPath, 7);
            var nesRawHash = await hasher.ComputeHashAsync(nesRawPath, 7);
            Check(nesHeaderedHash.State == RomHashStates.Hashed && nesHeaderedHash.Hash == expectedNesMd5,
                $"NES iNES header stripped correctly ({nesHeaderedHash.Hash} vs {expectedNesMd5})");
            Check(nesRawHash.Hash == expectedNesMd5, "Headerless NES matches same hash");

            // 2b. NES inside .zip without extracting to disk
            var nesZipPath = Path.Combine(hashDir, "mario.zip");
            using (var zip = ZipFile.Open(nesZipPath, ZipArchiveMode.Create))
            {
                var readme = zip.CreateEntry("readme.txt");
                using (var writer = new StreamWriter(readme.Open())) writer.Write("ignored");
                var romEntry = zip.CreateEntry("Super Mario Bros (USA).nes");
                using var s = romEntry.Open();
                s.Write(nesHeader);
                s.Write(nesPayload);
            }
            var nesZipHash = await hasher.ComputeHashAsync(nesZipPath, 7);
            Check(nesZipHash.State == RomHashStates.Hashed && nesZipHash.Hash == expectedNesMd5,
                "ZIP NES ROM produces exact same rcheevos hash");
            Check(nesZipHash.ArchiveEntryName == "Super Mario Bros (USA).nes", "ZIP entry name recorded");

            // 2c. SNES 512-byte SMC copier header stripping
            var snesPayload = Enumerable.Range(0, 8192).Select(i => (byte)((i * 17 + 7) & 0xFF)).ToArray();
            var expectedSnesMd5 = Convert.ToHexString(MD5.HashData(snesPayload)).ToLowerInvariant();
            var smcHeader = new byte[512];
            smcHeader[0] = 0xAA;
            var snesSmcPath = Path.Combine(hashDir, "zelda.smc");
            var snesSfcPath = Path.Combine(hashDir, "zelda.sfc");
            await File.WriteAllBytesAsync(snesSmcPath, [.. smcHeader, .. snesPayload]);
            await File.WriteAllBytesAsync(snesSfcPath, snesPayload);
            var snesSmcHash = await hasher.ComputeHashAsync(snesSmcPath, 3);
            var snesSfcHash = await hasher.ComputeHashAsync(snesSfcPath, 3);
            Check(snesSmcHash.Hash == expectedSnesMd5 && snesSfcHash.Hash == expectedSnesMd5,
                "SNES 512-byte SMC copier header stripped identically to .sfc");

            // 2d. N64 endian normalization (.z64 == .v64 == .n64)
            var z64 = new byte[4096];
            z64[0] = 0x80; z64[1] = 0x37; z64[2] = 0x12; z64[3] = 0x40;
            for (var i = 4; i < z64.Length; i++) z64[i] = (byte)((i * 13 + 3) & 0xFF);
            var v64 = (byte[])z64.Clone();
            for (var i = 0; i < v64.Length; i += 2) (v64[i], v64[i + 1]) = (v64[i + 1], v64[i]);
            var n64 = (byte[])z64.Clone();
            for (var i = 0; i < n64.Length; i += 4)
            {
                (n64[i], n64[i + 3]) = (n64[i + 3], n64[i]);
                (n64[i + 1], n64[i + 2]) = (n64[i + 2], n64[i + 1]);
            }
            var expectedN64Md5 = Convert.ToHexString(MD5.HashData(z64)).ToLowerInvariant();
            var z64Path = Path.Combine(hashDir, "game.z64");
            var v64Path = Path.Combine(hashDir, "game.v64");
            var n64Path = Path.Combine(hashDir, "game.n64");
            await File.WriteAllBytesAsync(z64Path, z64);
            await File.WriteAllBytesAsync(v64Path, v64);
            await File.WriteAllBytesAsync(n64Path, n64);
            Check((await hasher.ComputeHashAsync(z64Path, 2)).Hash == expectedN64Md5, "N64 .z64 hash matches");
            Check((await hasher.ComputeHashAsync(v64Path, 2)).Hash == expectedN64Md5, "N64 .v64 byte-swapped hash matches .z64");
            Check((await hasher.ComputeHashAsync(n64Path, 2)).Hash == expectedN64Md5, "N64 .n64 little-endian hash matches .z64");

            // 2e. Nintendo DS (rc_hash_nds: 0x160 header + ARM9 + ARM7 + 0xA00 icon)
            var ndsBytes = new byte[0x4000];
            BinaryPrimitives.WriteUInt32LittleEndian(ndsBytes.AsSpan(0x20, 4), 0x0400); // arm9 offset
            BinaryPrimitives.WriteUInt32LittleEndian(ndsBytes.AsSpan(0x2C, 4), 0x0200); // arm9 size
            BinaryPrimitives.WriteUInt32LittleEndian(ndsBytes.AsSpan(0x30, 4), 0x0800); // arm7 offset
            BinaryPrimitives.WriteUInt32LittleEndian(ndsBytes.AsSpan(0x3C, 4), 0x0100); // arm7 size
            BinaryPrimitives.WriteUInt32LittleEndian(ndsBytes.AsSpan(0x68, 4), 0x1000); // icon offset
            for (var i = 0x400; i < 0x1A00; i++) ndsBytes[i] = (byte)(i & 0xFF);
            var ndsExpectedBuf = new byte[0x160 + 0x200 + 0x100 + 0xA00];
            Buffer.BlockCopy(ndsBytes, 0, ndsExpectedBuf, 0, 0x160);
            Buffer.BlockCopy(ndsBytes, 0x400, ndsExpectedBuf, 0x160, 0x200);
            Buffer.BlockCopy(ndsBytes, 0x800, ndsExpectedBuf, 0x160 + 0x200, 0x100);
            Buffer.BlockCopy(ndsBytes, 0x1000, ndsExpectedBuf, 0x160 + 0x200 + 0x100, 0xA00);
            var expectedNdsMd5 = Convert.ToHexString(MD5.HashData(ndsExpectedBuf)).ToLowerInvariant();
            var ndsPath = Path.Combine(hashDir, "test.nds");
            await File.WriteAllBytesAsync(ndsPath, ndsBytes);
            var ndsHash = await hasher.ComputeHashAsync(ndsPath, 18);
            Check(ndsHash.State == RomHashStates.Hashed && ndsHash.Hash == expectedNdsMd5, "NDS rc_hash_nds matches exact layout");

            // 2f. Unsupported optical container (.chd) returns UnsupportedFormat gracefully
            var chdPath = Path.Combine(hashDir, "disc.chd");
            await File.WriteAllBytesAsync(chdPath, Encoding.ASCII.GetBytes("MComprHD-dummy"));
            var chdHash = await hasher.ComputeHashAsync(chdPath, 12);
            Check(chdHash.State == RomHashStates.UnsupportedFormat && chdHash.Hash is null,
                "PS1 .chd returns UnsupportedFormat cleanly for manual fallback");

            // 3. Emulator auto-detection (RetroArch cores + standalone)
            var fakeEmuRoot = Path.Combine(tempRoot, "emulators");
            var raDir = Path.Combine(fakeEmuRoot, "RetroArch");
            var raCoresDir = Path.Combine(raDir, "cores");
            var duckDir = Path.Combine(fakeEmuRoot, "DuckStation");
            Directory.CreateDirectory(raCoresDir);
            Directory.CreateDirectory(duckDir);
            var raExe = Path.Combine(raDir, "retroarch.exe");
            var snesCore = Path.Combine(raCoresDir, "snes9x_libretro.dll");
            var gbaCore = Path.Combine(raCoresDir, "mgba_libretro.dll");
            var duckExe = Path.Combine(duckDir, "duckstation-qt-x64-ReleaseLTCG.exe");
            await File.WriteAllBytesAsync(raExe, [0x4D, 0x5A]);
            await File.WriteAllBytesAsync(snesCore, [0x4D, 0x5A]);
            await File.WriteAllBytesAsync(gbaCore, [0x4D, 0x5A]);
            await File.WriteAllBytesAsync(duckExe, [0x4D, 0x5A]);

            var detector = new EmulatorDetectorService();
            var detected = detector.DetectInstalledEmulators([fakeEmuRoot]);
            var detectedSnesRa = detected.FirstOrDefault(e => e.PresetKey == "retroarch" && e.SystemKey == "snes" && e.ExecutablePath.Equals(raExe, StringComparison.OrdinalIgnoreCase));
            var detectedGbaRa = detected.FirstOrDefault(e => e.PresetKey == "retroarch" && e.SystemKey == "gba" && e.ExecutablePath.Equals(raExe, StringComparison.OrdinalIgnoreCase));
            var detectedDuck = detected.FirstOrDefault(e => e.PresetKey == "duckstation" && e.ExecutablePath.Equals(duckExe, StringComparison.OrdinalIgnoreCase));
            Check(detectedSnesRa is not null && detectedSnesRa.ArgumentsTemplate.Contains("snes9x_libretro.dll", StringComparison.OrdinalIgnoreCase),
                "RetroArch SNES core auto-detected with -L argument template");
            Check(detectedGbaRa is not null, "RetroArch GBA core auto-detected");
            Check(detectedDuck is not null, "Standalone DuckStation auto-detected");

            // 4. Mock RetroAchievements API + Hash Index + ROM Scan + Import + Relocation + UserConfirmed precedence
            var noSetPayload = Enumerable.Range(0, 4096).Select(i => (byte)((i * 7 + 1) & 0xFF)).ToArray();
            var noSetHash = Convert.ToHexString(MD5.HashData(noSetPayload)).ToLowerInvariant();
            var unmatchedPayload = Enumerable.Range(0, 4096).Select(i => (byte)((i * 11 + 5) & 0xFF)).ToArray();

            var gameListJson = $$"""
                [
                  {
                    "ID": 228,
                    "Title": "Super Mario World",
                    "ConsoleID": 3,
                    "ImageIcon": "/Images/000228.png",
                    "ImageBoxArt": "/Images/box228.png",
                    "NumAchievements": 2,
                    "Points": 35,
                    "Hashes": ["{{expectedSnesMd5}}"]
                  },
                  {
                    "ID": 9999,
                    "Title": "Homebrew Demo",
                    "ConsoleID": 3,
                    "ImageIcon": "/Images/009999.png",
                    "NumAchievements": 0,
                    "Points": 0,
                    "Hashes": ["{{noSetHash}}"]
                  },
                  {
                    "ID": 355,
                    "Title": "The Legend of Zelda: A Link to the Past",
                    "ConsoleID": 3,
                    "ImageIcon": "/Images/000355.png",
                    "NumAchievements": 50,
                    "Points": 400,
                    "Hashes": ["11111111111111111111111111111111"]
                  }
                ]
                """;

            var raHttpHandler = new SyntheticRaHttpHandler(gameListJson);
            using var raHttp = new HttpClient(raHttpHandler);
            var raApi = new RetroAchievementsApiClient(raHttp);
            var raCreds = new RetroAchievementsCredentialStore(store);
            var raProvider = new RetroAchievementsAchievementProvider(raApi, raCreds, store);
            var raIndexService = new RetroAchievementsHashIndexService(store, raApi, raCreds);
            var scanner = new RomScannerService(store, hasher, raIndexService);

            await raProvider.ConnectAsync("RetroTester", "synthetic-ra-web-key");

            var savedEmu = await store.SaveEmulatorProfileAsync(detectedSnesRa!);
            var snesRomDir = Path.Combine(tempRoot, "roms-snes");
            Directory.CreateDirectory(snesRomDir);
            var romMatchedPath = Path.Combine(snesRomDir, "Super Mario World (USA).smc");
            var romNoSetPath = Path.Combine(snesRomDir, "Homebrew Demo (Unl).sfc");
            var romUnknownPath = Path.Combine(snesRomDir, "Custom Hack (Hack).sfc");
            await File.WriteAllBytesAsync(romMatchedPath, [.. smcHeader, .. snesPayload]);
            await File.WriteAllBytesAsync(romNoSetPath, noSetPayload);
            await File.WriteAllBytesAsync(romUnknownPath, unmatchedPayload);

            var snesFolder = await store.SaveRomScanFolderAsync(new RomScanFolder(
                0, snesRomDir, "snes", 3, savedEmu.Id, true, "", true, null));

            var preview = await scanner.ScanFolderAsync(snesFolder, savedEmu, refreshRaIndex: true);
            Check(raHttpHandler.GameListCalls == 1, "API_GetGameList fetched once for console 3");
            Check(preview.ReadyCount == 3, $"Preview found 3 ROMs, got {preview.ReadyCount}");
            Check(preview.RaMatchedCount == 1, $"Preview matched 1 RA set, got {preview.RaMatchedCount}");
            Check(preview.NoSetCount == 1, $"Preview identified 1 NoSet RA title, got {preview.NoSetCount}");
            Check(preview.UnmatchedCount == 1, $"Preview kept 1 Unmatched hack, got {preview.UnmatchedCount}");

            // Second scan uses cached RA index (0 additional HTTP calls)
            var previewCached = await scanner.ScanFolderAsync(snesFolder, savedEmu, refreshRaIndex: false);
            Check(previewCached.UsedCachedRaIndex && raHttpHandler.GameListCalls == 1,
                "Second scan uses local SQLite RA hash cache with 0 API calls");

            var import1 = await store.ImportScannedRomsAsync(snesFolder, savedEmu, preview.Candidates);
            Check(import1.Added == 3 && import1.RaLinked == 1,
                $"Initial import added 3 ROMs and linked 1 RA set ({import1.Added}/{import1.RaLinked})");

            var games = await store.GetGamesAsync("", "all", "");
            var smwGame = games.FirstOrDefault(g => g.Title == "Super Mario World");
            Check(smwGame is not null && smwGame.Platform == "Super Nintendo", "Imported ROM uses concrete console name in Platform");
            var smwCopy = smwGame!.Copies.Single(c => c.Store == "Emulador");
            Check(GameArtworkResolver.StoreCover(smwCopy) == "https://media.retroachievements.org/Images/box228.png",
                "RA BoxArt URL is exposed as automatic fallback cover for Emulador copy");

            // 5. Multi-disc .m3u + .cue + .bin suppression test
            var ps1Dir = Path.Combine(tempRoot, "roms-ps1");
            Directory.CreateDirectory(ps1Dir);
            var disc1Bin = Path.Combine(ps1Dir, "FF7 (Disc 1).bin");
            var disc2Bin = Path.Combine(ps1Dir, "FF7 (Disc 2).bin");
            var disc1Cue = Path.Combine(ps1Dir, "FF7 (Disc 1).cue");
            var disc2Cue = Path.Combine(ps1Dir, "FF7 (Disc 2).cue");
            var ff7M3u = Path.Combine(ps1Dir, "Final Fantasy VII (USA).m3u");
            await File.WriteAllBytesAsync(disc1Bin, new byte[2352]);
            await File.WriteAllBytesAsync(disc2Bin, new byte[2352]);
            await File.WriteAllTextAsync(disc1Cue, "FILE \"FF7 (Disc 1).bin\" BINARY\n  TRACK 01 MODE2/2352\n    INDEX 01 00:00:00\n");
            await File.WriteAllTextAsync(disc2Cue, "FILE \"FF7 (Disc 2).bin\" BINARY\n  TRACK 01 MODE2/2352\n    INDEX 01 00:00:00\n");
            await File.WriteAllTextAsync(ff7M3u, "FF7 (Disc 1).cue\nFF7 (Disc 2).cue\n");

            var ps1Folder = await store.SaveRomScanFolderAsync(new RomScanFolder(
                0, ps1Dir, "ps1", 12, savedEmu.Id, true, "", true, null));
            var ps1Preview = await scanner.ScanFolderAsync(ps1Folder, savedEmu, refreshRaIndex: false);
            Check(ps1Preview.Candidates.Count == 1 && ps1Preview.Candidates[0].RomPath.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase),
                $"Multi-disc .m3u imports as 1 entry (got {ps1Preview.Candidates.Count})");
            Check(ps1Preview.SkippedTrackFiles == 2, $"Referenced .cue discs suppressed ({ps1Preview.SkippedTrackFiles})");

            // 6. Move/rename ROM relocation preserves GameId & GameCopyId
            var movedDir = Path.Combine(snesRomDir, "Classics");
            Directory.CreateDirectory(movedDir);
            var movedSmwPath = Path.Combine(movedDir, "SMW Renamed (USA).smc");
            File.Move(romMatchedPath, movedSmwPath);
            // Delete unmatched hack to test non-destructive missing marking
            File.Delete(romUnknownPath);

            var previewAfterMove = await scanner.ScanFolderAsync(snesFolder, savedEmu, refreshRaIndex: false);
            var import2 = await store.ImportScannedRomsAsync(snesFolder, savedEmu, previewAfterMove.Candidates);
            Check(import2.Relocated == 1, $"Moved ROM relocated in-place without duplicating (Relocated={import2.Relocated})");
            Check(import2.MarkedMissing == 1, $"Deleted ROM marked NotInstalled without deleting history (MarkedMissing={import2.MarkedMissing})");

            var gamesAfterMove = await store.GetGamesAsync("", "all", "");
            var relocatedCopy = gamesAfterMove.Single(g => g.Id == smwGame.Id).Copies.Single(c => c.Id == smwCopy.Id);
            Check(string.Equals(relocatedCopy.ExternalId, movedSmwPath, StringComparison.OrdinalIgnoreCase),
                "Relocated copy updated ExternalId while keeping original CopyId and GameId");

            // 7. Retired ROM is never re-imported
            var retiredTarget = gamesAfterMove.First(g => g.Title == "Homebrew Demo").Copies.Single();
            await store.SetGameCopyRetiredAsync(retiredTarget.Id, true);
            var previewRetired = await scanner.ScanFolderAsync(snesFolder, savedEmu, refreshRaIndex: false);
            var importRetired = await store.ImportScannedRomsAsync(snesFolder, savedEmu, previewRetired.Candidates);
            Check(importRetired.SkippedRetired == 1 && importRetired.Added == 0, "Retired ROM is respected and not re-imported");

            // 8. End-to-end RetroAchievements sync on bound Emulador copy (Softcore + Hardcore + 1 single platinum)
            var syncService = new AchievementSyncService(store, [], null, [raProvider]);
            var batchSoftcore = await syncService.SyncAllTitlesAsync("RetroAchievements", AchievementMode.Softcore, forceRefresh: true);
            Check(batchSoftcore.Updated == 1 && batchSoftcore.Failed == 0,
                $"Batch RA title sync included ROM-bound game not in user history (Updated={batchSoftcore.Updated})");

            var singleHardcore = await syncService.SyncBoundEmulatorCopyAsync(relocatedCopy, AchievementMode.Hardcore, forceRefresh: true);
            Check(singleHardcore.Definitions == 2 && singleHardcore.Unlocked == 1 && singleHardcore.ProgressComplete,
                $"Single emulator copy Hardcore sync returned 1/2 ({singleHardcore.Unlocked}/{singleHardcore.Definitions})");

            var softcoreView = await store.GetAchievementViewAsync(relocatedCopy.Id, AchievementMode.Softcore);
            var hardcoreView = await store.GetAchievementViewAsync(relocatedCopy.Id, AchievementMode.Hardcore);
            Check(softcoreView.Achievements.Count == 2 && softcoreView.Achievements.Count(a => a.IsUnlocked) == 2,
                "Emulator copy Softcore view shows 2/2 unlocked directly on the game copy");
            Check(softcoreView.Status.Contains("Hardcore: 1/2", StringComparison.Ordinal),
                $"Softcore view surfaces Hardcore progress separately: '{softcoreView.Status}'");
            Check(hardcoreView.Achievements.Count == 2 && hardcoreView.Achievements.Count(a => a.IsUnlocked) == 1,
                "Emulator copy Hardcore view shows 1/2 unlocked separately");

            var cardSummaries = await store.GetAchievementCardSummariesAsync();
            Check(cardSummaries.TryGetValue(relocatedCopy.Id, out var cardSummary) && cardSummary.Unlocked == 2 && cardSummary.Total == 2,
                "Card achievement summary resolves bound RetroAchievements for Emulador copy");

            var profile = await store.GetProfileAsync();
            Check(profile.PlatinumGames == 1,
                $"Single LaunchLess platinum counted for completed official RA main set (got {profile.PlatinumGames})");

            // 9. Manual UserConfirmed binding survives automatic rescan without overwrite
            await store.BindRomToRetroAchievementsAsync(relocatedCopy.Id, "355", "The Legend of Zelda: A Link to the Past",
                "Super Nintendo", null, "UserConfirmed");
            var previewUserBound = await scanner.ScanFolderAsync(snesFolder, savedEmu, refreshRaIndex: false);
            await store.ImportScannedRomsAsync(snesFolder, savedEmu, previewUserBound.Candidates);
            var boundAfterRescan = await store.GetRetroAchievementsTargetForCopyAsync(relocatedCopy.Id);
            Check(boundAfterRescan?.ExternalTitleId == "355",
                "UserConfirmed manual RA binding is never overwritten by automatic hash rescan");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private sealed class SyntheticRaHttpHandler(string gameListJson) : HttpMessageHandler
    {
        public int GameListCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri?.AbsoluteUri ?? "";
            string body;
            if (uri.Contains("API_GetUserProfile.php", StringComparison.OrdinalIgnoreCase))
            {
                body = """{"User":"RetroTester","ULID":"01HRETROTESTER000000000001"}""";
            }
            else if (uri.Contains("API_GetGameList.php", StringComparison.OrdinalIgnoreCase))
            {
                GameListCalls++;
                body = gameListJson;
            }
            else if (uri.Contains("API_GetUserSummary.php", StringComparison.OrdinalIgnoreCase))
            {
                // Empty play history proves ROM-bound titles are synced even before playing on RA
                body = """{"RecentlyPlayed":[]}""";
            }
            else if (uri.Contains("API_GetGameInfoAndUserProgress.php", StringComparison.OrdinalIgnoreCase))
            {
                body = """
                    {
                      "ID": 228,
                      "Title": "Super Mario World",
                      "ConsoleName": "SNES",
                      "ParentGameID": 0,
                      "NumAchievements": 2,
                      "Achievements": {
                        "1001": {
                          "ID": 1001,
                          "Title": "Yoshi's Island 1",
                          "Description": "Clear Yoshi's Island 1",
                          "Points": 10,
                          "BadgeName": "12345",
                          "DateEarned": "2026-10-01 12:00:00",
                          "DateEarnedHardcore": "2026-10-01 12:00:00"
                        },
                        "1002": {
                          "ID": 1002,
                          "Title": "Star Road",
                          "Description": "Find Star Road",
                          "Points": 25,
                          "BadgeName": "12346",
                          "DateEarned": "2026-10-02 15:30:00"
                        }
                      }
                    }
                    """;
            }
            else
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
