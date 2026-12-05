using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Metadata;
using LaunchLess.Desktop.Services.Plugins;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static partial class Program
{
    private static async Task RunEmulationPlanChecksAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "LaunchLess-emulation-plan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // E0: Anti-takedown legal compliance audit
            var violations = EmulationCompliancePolicy.AuditBuiltInCatalogs();
            Check(violations.Count == 0, $"Emulation compliance audit passed with 0 violations (got: {string.Join("; ", violations)})");
            Check(!EmulationCompliancePolicy.IsSafeExternalUrl("http://insecure.example/"), "Non-HTTPS URL rejected");
            Check(!EmulationCompliancePolicy.IsSafeExternalUrl("https://example.com/prod.keys"), "Crypto key URL rejected");
            Check(!EmulationCompliancePolicy.IsSafeExternalUrl("https://example.com/freeroms"), "ROM site URL rejected");
            Check(EmulationCompliancePolicy.IsSafeExternalUrl("https://www.retroarch.com/"), "Official HTTPS project URL allowed");

            // E1: Expanded system catalog & presets
            Check(EmulationSystemCatalog.All.Count >= 45, $"System catalog expanded to >=45 systems (got {EmulationSystemCatalog.All.Count})");
            Check(EmulationSystemCatalog.All.Select(s => s.Family).Distinct().Count() == 6, "All 6 geometric EmulationSystemFamily groups represented");
            Check(EmulatorPresetCatalog.Presets.Count >= 30, $"Emulator presets expanded to >=30 (got {EmulatorPresetCatalog.Presets.Count})");
            Check(EmulatorPresetCatalog.FindByKey("rpcs3") is not null && EmulatorPresetCatalog.FindByKey("mame") is not null
                  && EmulatorPresetCatalog.FindByKey("scummvm") is not null && EmulatorPresetCatalog.FindByKey("dosbox-x") is not null,
                "Safe classic & open-source presets (RPCS3, MAME, ScummVM, DOSBox-X) registered");

            // E0: SQLite schema v48 + store CRUD
            var appDataDir = Path.Combine(tempRoot, "appdata");
            Directory.CreateDirectory(appDataDir);
            var dbPath = Path.Combine(appDataDir, "library.db");
            var store = new LibraryStore(dbPath);
            await store.InitializeAsync();
            var savedEmu = await store.SaveEmulatorProfileAsync(new EmulatorProfile(
                0, "DuckStation", "duckstation", Path.Combine(tempRoot, "duckstation.exe"),
                "-fullscreen -- \"{rom}\"", tempRoot, "", "ps1", false, true, DateTimeOffset.UtcNow));

            // E2: Sandboxed .zip extraction + cache reuse
            var zipFixture = Path.Combine(tempRoot, "game.zip");
            using (var zip = ZipFile.Open(zipFixture, ZipArchiveMode.Create))
            {
                var entry = zip.CreateEntry("subdir/TestGame.sfc");
                using var s = entry.Open();
                s.Write(Encoding.ASCII.GetBytes("SNES-ROM-BYTES-123456"));
            }
            var extractor = new RomArchiveExtractorService(Path.Combine(tempRoot, "cache"));
            var ext1 = await extractor.ExtractPrimaryRomAsync(zipFixture, "snes");
            Check(File.Exists(ext1.ExtractedFilePath) && !ext1.WasFromCache, "ZIP ROM extracted safely to sandboxed cache");
            var ext2 = await extractor.ExtractPrimaryRomAsync(zipFixture, "snes");
            Check(ext2.WasFromCache && ext2.ExtractedFilePath == ext1.ExtractedFilePath, "Second extraction hits LRU cache");

            // E2: Multi-disc auto-grouping + .m3u non-destructive generation + folder exclusions + DAT/MAME XML
            var multiDir = Path.Combine(tempRoot, "ps1-multi");
            Directory.CreateDirectory(multiDir);
            var d1 = Path.Combine(multiDir, "Chrono Cross (USA) (Disc 1).cue");
            var d2 = Path.Combine(multiDir, "Chrono Cross (USA) (Disc 2).cue");
            var beta = Path.Combine(multiDir, "Chrono Cross (Beta).cue");
            await File.WriteAllTextAsync(d1, "FILE \"d1.bin\" BINARY\n");
            await File.WriteAllTextAsync(d2, "FILE \"d2.bin\" BINARY\n");
            await File.WriteAllTextAsync(beta, "FILE \"beta.bin\" BINARY\n");

            var folder = await store.SaveRomScanFolderAsync(new RomScanFolder(0, multiDir, "ps1", 12, savedEmu.Id, true, "", true, null));
            await store.SaveRomFolderExclusionAsync(new RomFolderExclusion(0, folder.Id, "*(Beta)*", IsRegex: false, IsEnabled: true));

            var hasher = new RomHashCalculator();
            var scanner = new RomScannerService(store, hasher);
            var preview = await scanner.ScanFolderAsync(folder, savedEmu);
            Check(preview.Candidates.Count == 2, $"Exclusion rule skipped Beta ROM leaving 2 discs (got {preview.Candidates.Count})");
            Check(preview.SkippedFileDetails.Any(s => s.ReasonCode == "ExcludedByRule"), "Excluded ROM recorded with ExcludedByRule");

            var importReport = await store.ImportScannedRomsAsync(folder, savedEmu, preview.Candidates);
            Check(importReport.Added == 1 && importReport.MultiDiscGrouped == 1,
                $"Multi-disc loose files collapsed into 1 game (Added={importReport.Added}, MultiDiscGrouped={importReport.MultiDiscGrouped})");

            var importedGames = await store.GetGamesAsync("", "all", "");
            var chronoCopy = importedGames.Single(g => g.Title == "Chrono Cross").Copies.Single();
            var discEntries = await store.GetRomDiscEntriesAsync(chronoCopy.Id);
            Check(discEntries.Count == 2 && discEntries[0].DiscNumber == 1 && discEntries[1].DiscNumber == 2,
                $"2 RomDiscEntries persisted for multi-disc copy (got {discEntries.Count})");

            var m3uPath = await RomMultiDiscService.GenerateM3uPlaylistAsync("Chrono Cross", discEntries);
            Check(File.Exists(m3uPath) && File.Exists(d1) && File.Exists(d2), "Non-destructive .m3u created without altering original discs");
            var m3uLines = await File.ReadAllLinesAsync(m3uPath);
            Check(m3uLines.Length == 2 && m3uLines[0].EndsWith("(Disc 1).cue"), "Generated .m3u contains relative disc paths in order");

            // E2: Per-game extras (override + preferred disc + manual path)
            var extras = await store.SaveRomGameExtrasAsync(new RomGameExtras(
                chronoCopy.Id, savedEmu.Id, "-custom \"{rom}\"", "", "", "", "", PreferredDiscNumber: 2, DateTimeOffset.UtcNow));
            var loadedExtras = await store.GetRomGameExtrasAsync(chronoCopy.Id);
            Check(loadedExtras?.PreferredDiscNumber == 2 && loadedExtras.OverrideArguments == "-custom \"{rom}\"", "RomGameExtras persisted");
            var resolvedDisc = RomMultiDiscService.ResolveDiscLaunchPath(d1, discEntries, loadedExtras?.PreferredDiscNumber);
            Check(string.Equals(resolvedDisc, d2, StringComparison.OrdinalIgnoreCase), "Preferred disc #2 resolved for launch");

            // E2: Offline DAT / MAME XML parsing & title enrichment
            var mameXml = """
                <?xml version="1.0"?>
                <mame>
                  <machine name="neogeo" isbios="yes"><description>Neo-Geo BIOS</description></machine>
                  <machine name="mslug"><description>Metal Slug - Super Vehicle-001</description><driver status="good"/><rom name="201-p1.p1" crc="08d8daa5"/></machine>
                  <machine name="mslug_clone" cloneof="mslug"><description>Metal Slug Clone</description><driver status="good"/></machine>
                  <machine name="broken"><description>Broken Game</description><driver status="preliminary"/></machine>
                </mame>
                """;
            var datPath = Path.Combine(tempRoot, "mame.xml");
            await File.WriteAllTextAsync(datPath, mameXml);
            var datService = new RomDatCatalogService(store);
            var datSource = await datService.ImportDatFileAsync("arcade", datPath);
            Check(datSource.EntryCount == 1, $"DAT filter excluded BIOS, clone, and preliminary game leaving 1 entry (got {datSource.EntryCount})");
            var datMatch = await store.FindUserDatMatchAsync("arcade", "mslug.zip");
            Check(datMatch?.Title == "Metal Slug - Super Vehicle-001", "Offline DAT resolved readable arcade game title");

            // E3: Extended rcheevos hashing
            var hashDir = Path.Combine(tempRoot, "hashes");
            Directory.CreateDirectory(hashDir);

            // Arcade filename MD5
            var arcadeZip = Path.Combine(hashDir, "mslug.zip");
            await File.WriteAllBytesAsync(arcadeZip, [1, 2, 3]);
            var arcadeHash = await hasher.ComputeHashAsync(arcadeZip, 27);
            var expectedArcade = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("mslug"))).ToLowerInvariant();
            Check(arcadeHash.State == RomHashStates.Hashed && arcadeHash.Hash == expectedArcade, "Arcade rc_hash_arcade matches filename MD5");

            // Atari 7800 128-byte header skip
            var a78Payload = Enumerable.Range(0, 2048).Select(i => (byte)(i & 0xFF)).ToArray();
            var a78Hdr = new byte[128];
            Encoding.ASCII.GetBytes("ATARI7800").CopyTo(a78Hdr, 1);
            var a78Path = Path.Combine(hashDir, "centipede.a78");
            await File.WriteAllBytesAsync(a78Path, [.. a78Hdr, .. a78Payload]);
            var a78Hash = await hasher.ComputeHashAsync(a78Path, 51);
            Check(a78Hash.Hash == Convert.ToHexString(MD5.HashData(a78Payload)).ToLowerInvariant(), "Atari 7800 128B header stripped cleanly");

            // Atari Lynx 64-byte header skip
            var lynxPayload = Enumerable.Range(0, 1024).Select(i => (byte)((i * 5) & 0xFF)).ToArray();
            var lynxHdr = new byte[64];
            Encoding.ASCII.GetBytes("LYNX").CopyTo(lynxHdr, 0);
            var lynxPath = Path.Combine(hashDir, "chips.lnx");
            await File.WriteAllBytesAsync(lynxPath, [.. lynxHdr, .. lynxPayload]);
            var lynxHash = await hasher.ComputeHashAsync(lynxPath, 13);
            Check(lynxHash.Hash == Convert.ToHexString(MD5.HashData(lynxPayload)).ToLowerInvariant(), "Atari Lynx 64B header stripped cleanly");

            // Sega Saturn 512B header
            var saturnSector = new byte[2048];
            Encoding.ASCII.GetBytes("SEGA SEGASATURN ").CopyTo(saturnSector, 0);
            var saturnPath = Path.Combine(hashDir, "nights.iso");
            await File.WriteAllBytesAsync(saturnPath, saturnSector);
            var saturnHash = await hasher.ComputeHashAsync(saturnPath, 39);
            Check(saturnHash.State == RomHashStates.Hashed && saturnHash.Hash == Convert.ToHexString(MD5.HashData(saturnSector[..512])).ToLowerInvariant(),
                "Sega Saturn sector 0 512B header hash computed");

            // Sega CD 512B header
            var scdSector = new byte[2048];
            Encoding.ASCII.GetBytes("SEGADISCSYSTEM  ").CopyTo(scdSector, 0);
            var scdPath = Path.Combine(hashDir, "soniccd.iso");
            await File.WriteAllBytesAsync(scdPath, scdSector);
            var scdHash = await hasher.ComputeHashAsync(scdPath, 9);
            Check(scdHash.State == RomHashStates.Hashed && scdHash.Hash == Convert.ToHexString(MD5.HashData(scdSector[..512])).ToLowerInvariant(),
                "Sega CD sector 0 512B header hash computed");

            // E4: Offline BIOS verifier (Verified, HashMismatch, Missing)
            var biosDir = Path.Combine(tempRoot, "bios");
            Directory.CreateDirectory(biosDir);
            var badBios = Path.Combine(biosDir, "scph5501.bin");
            await File.WriteAllBytesAsync(badBios, Encoding.ASCII.GetBytes("wrong-content"));
            var biosService = new BiosVerificationService();
            var biosResults = await biosService.VerifyLocalBiosAsync([biosDir], ["ps1"]);
            Check(biosResults.Any(r => r.Requirement.FileName == "scph5501.bin" && r.Status == BiosVerificationStatus.HashMismatch),
                "BIOS verifier flagged mismatched MD5 offline");
            Check(biosResults.Any(r => r.Requirement.FileName == "scph5500.bin" && r.Status == BiosVerificationStatus.Missing),
                "BIOS verifier flagged missing file offline");

            // E4: Official installer plan (no binary hosting)
            var raPreset = EmulatorPresetCatalog.FindByKey("retroarch")!;
            var installPlan = OfficialEmulatorInstallerService.BuildInstallPlan(raPreset);
            Check(installPlan.OfficialWebsiteUrl == "https://www.retroarch.com/" && !string.IsNullOrWhiteSpace(installPlan.CommandPreview),
                "Official installer plan generated safely");

            // E4: Opt-in Config Sync with diff preview + atomic .bak + restore
            var raDir = Path.Combine(tempRoot, "RetroArch");
            Directory.CreateDirectory(raDir);
            var raCfgPath = Path.Combine(raDir, "retroarch.cfg");
            var originalCfg = "video_fullscreen = \"false\"\ncustom_user_option = \"keep-me\"\n";
            await File.WriteAllTextAsync(raCfgPath, originalCfg);
            var raProfile = new EmulatorProfile(0, "RetroArch", "retroarch", Path.Combine(raDir, "retroarch.exe"),
                "-L core \"{rom}\"", raDir, "", "", false, true, DateTimeOffset.UtcNow);
            var diff = EmulatorConfigSyncService.BuildPreview(raProfile, new EmulatorConfigSyncOptions(
                RetroAchievementsUsername: "Player1",
                EnableFullscreen: true,
                EnableRetroArchLocalhostUdp: true));
            Check(diff is not null && diff.Changes.Count >= 4, $"Config diff preview computed ({diff?.Changes.Count} changes)");
            var applied = await EmulatorConfigSyncService.ApplyPreviewAsync(diff!);
            Check(applied && File.Exists(diff!.BackupFilePath), "Config applied and .launchless.bak created");
            var updatedCfg = await File.ReadAllTextAsync(raCfgPath);
            Check(updatedCfg.Contains("cheevos_username = \"Player1\"") && updatedCfg.Contains("custom_user_option = \"keep-me\""),
                "Config sync updated target keys while preserving existing user lines");
            Check(EmulatorConfigSyncService.RestoreBackup(raCfgPath), "Backup .bak restored cleanly");
            Check((await File.ReadAllTextAsync(raCfgPath)) == originalCfg, "Restored retroarch.cfg matches original byte-for-byte");

            // E5: Retro scraper parsers + DPAPI credential store + Local PDF manual discovery
            var retroCreds = new RetroScraperCredentialStore(store, new DpapiPluginSecretProtector());
            await retroCreds.SaveScreenScraperAsync(new ScreenScraperCredentials("RetroUser", "SecretPass123"));
            var loadedSs = await retroCreds.GetScreenScraperAsync();
            Check(loadedSs?.UserName == "RetroUser" && loadedSs.Password == "SecretPass123", "ScreenScraper credentials encrypted round-trip");

            var ssJson = """
                {
                  "id": "42",
                  "noms": [{"region": "eu", "text": "Super Metroid"}],
                  "synopsis": [{"langue": "es", "text": "Aventura clásica en Zebes."}],
                  "systeme": {"text": "Super Nintendo"},
                  "dates": [{"region": "eu", "text": "1994-07-28"}],
                  "medias": [
                    {"type": "box-2D", "url": "https://screenscraper.fr/box2d.png"},
                    {"type": "wheel", "url": "https://screenscraper.fr/wheel.png"}
                  ]
                }
                """;
            using (var doc = JsonDocument.Parse(ssJson))
            {
                var parsed = ScreenScraperMetadataProvider.ParseGameElement(doc.RootElement);
                Check(parsed?.Title == "Super Metroid"
                      && parsed.Fields[GameMetadataField.Description] == "Aventura clásica en Zebes."
                      && parsed.Images[MetadataImageRole.Cover] == "https://screenscraper.fr/box2d.png",
                    "ScreenScraper parser extracted localized Spanish metadata and boxart");
            }

            var tgdbJson = """
                {
                  "data": {"games": [{"id": 100, "game_title": "Chrono Trigger", "release_date": "1995-03-11", "overview": "Classic RPG."}]},
                  "include": {"boxart": {"base_url": {"medium": "https://cdn.thegamesdb.net/images/medium/"}, "data": {"100": [{"side": "front", "filename": "boxart/100.jpg"}]}}}
                }
                """;
            using (var doc = JsonDocument.Parse(tgdbJson))
            {
                var tgdb = TheGamesDbMetadataProvider.ParseGamesResponse(doc.RootElement);
                Check(tgdb.Count == 1 && tgdb[0].Title == "Chrono Trigger"
                      && tgdb[0].Images[MetadataImageRole.Cover] == "https://cdn.thegamesdb.net/images/medium/boxart/100.jpg",
                    "TheGamesDB parser extracted title, date, and boxart");
            }

            var manualsDir = Path.Combine(multiDir, "Manuals");
            Directory.CreateDirectory(manualsDir);
            var manualPdf = Path.Combine(manualsDir, "Chrono Cross.pdf");
            await File.WriteAllBytesAsync(manualPdf, Encoding.ASCII.GetBytes("%PDF-1.4\n"));
            var foundManual = RomManualService.FindLocalManualPdf(d1, "Chrono Cross");
            Check(string.Equals(foundManual, manualPdf, StringComparison.OrdinalIgnoreCase), "Local PDF manual discovered in Manuals/ subfolder");

            // E6: RetroArch UDP Hardcore guard, Shader scanner & Classic controller maps
            var udp = new RetroArchUdpClient(55359);
            var blocked = await udp.SendCommandAsync(RetroArchUdpCommand.SaveState, isHardcoreMode: true);
            Check(!blocked.Sent && blocked.BlockedByHardcore, "RetroArch SaveState automatically blocked in RA Hardcore mode");
            var shaderDir = Path.Combine(raDir, "shaders", "shaders_slang", "crt");
            Directory.CreateDirectory(shaderDir);
            var crtShader = Path.Combine(shaderDir, "crt-lottes.slangp");
            await File.WriteAllTextAsync(crtShader, "shaders = 1\n");
            var shaders = RetroArchShaderCatalogService.DiscoverInstalledShaders(Path.Combine(raDir, "retroarch.exe"));
            Check(shaders.Count == 1 && shaders[0].DisplayName == "crt-lottes", "Installed RetroArch CRT shader discovered");
            var overrideCfg = await RetroArchShaderCatalogService.WriteGameOverrideAsync(Path.Combine(raDir, "retroarch.exe"), "snes", "smw", crtShader);
            Check(File.Exists(overrideCfg) && (await File.ReadAllTextAsync(overrideCfg)).Contains("crt-lottes.slangp"), "Per-game shader override written");
            var snesMap = ConsoleControllerMapCatalog.GetForSystem("snes");
            Check(snesMap.Bindings.Count >= 4 && snesMap.SystemDisplayName == "Super Nintendo", "Classic controller map resolved");

            // E8: Visual Save States + Save Target registration + Portable relative path
            var statesDir = Path.Combine(raDir, "states");
            var savesDir = Path.Combine(raDir, "saves");
            Directory.CreateDirectory(statesDir);
            Directory.CreateDirectory(savesDir);
            var stateFile = Path.Combine(statesDir, "Chrono Cross.state2");
            var stateThumb = stateFile + ".png";
            await File.WriteAllBytesAsync(stateFile, new byte[256]);
            await File.WriteAllBytesAsync(stateThumb, [0x89, 0x50, 0x4E, 0x47]);
            var scannedStates = EmulatorSaveManagerService.ScanSaveStates([raProfile], "Chrono Cross.cue");
            Check(scannedStates.Count == 1 && scannedStates[0].SlotNumber == 2 && scannedStates[0].ThumbnailPath == stateThumb,
                "Save state with slot #2 and PNG thumbnail indexed");

            var chronoGame = importedGames.Single(g => g.Title == "Chrono Cross");
            var registeredTargets = await EmulatorSaveManagerService.RegisterEmulatorSaveTargetsForGameAsync(store, chronoGame.Id, raProfile);
            Check(registeredTargets == 1, "Emulator saves/ folder bound to LaunchLess transactional snapshots");

            var portable = EmulatorSaveManagerService.ToPortablePath(d1, tempRoot);
            Check(portable.StartsWith("{portable}/", StringComparison.Ordinal)
                  && string.Equals(EmulatorSaveManagerService.ResolvePortablePath(portable, tempRoot), d1, StringComparison.OrdinalIgnoreCase),
                "Portable relative path conversion round-trips cleanly");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
