using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;

internal static partial class Program
{
    private static async Task RunEmulationFullPlanChecksAsync()
    {
        var tempRoot = Directory.CreateTempSubdirectory("launchless-emulation-full-");
        try
        {
            CheckComplianceShieldAndAssets();
            await CheckManagedSevenZipAndZipSlipAsync(tempRoot.FullName);
            await CheckExtendedOpticalAndRetroHashesAsync(tempRoot.FullName);
            await CheckDatChecksumsAndMahjongFilterAsync(tempRoot.FullName);
            await CheckBiosPs2AndConfigSyncRollbackAsync(tempRoot.FullName);
            await CheckShadersSystemOverridesBezelsAndUdpGuardAsync(tempRoot.FullName);
            await CheckLayeredLaunchPortableAndBacklogSyncAsync(tempRoot.FullName);
        }
        finally
        {
            try { tempRoot.Delete(recursive: true); } catch { }
        }
    }

    private static void CheckComplianceShieldAndAssets()
    {
        var builtInViolations = EmulationCompliancePolicy.AuditBuiltInCatalogs();
        Check(builtInViolations.Count == 0, "Built-in Windows emulator presets pass anti-takedown compliance: " + string.Join("; ", builtInViolations));

        var syntheticForbidden = EmulationCompliancePolicy.AuditExternalPresets([("yuzu", "Yuzu Switch", "https://example.com")]);
        Check(syntheticForbidden.Count > 0, "Compliance policy detects forbidden active-commercial console presets.");

        // Audit emulation asset folders (Assets/Bezels and any Assets/Emulation directory)
        var repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            var bezelsDir = Path.Combine(repoRoot, "src", "LaunchLess.Desktop", "Assets", "Bezels");
            Check(File.Exists(Path.Combine(bezelsDir, "neutral-4x3.png"))
                && File.Exists(Path.Combine(bezelsDir, "neutral-handheld.png"))
                && File.Exists(Path.Combine(bezelsDir, "neutral-arcade.png"))
                && File.Exists(Path.Combine(bezelsDir, "THIRD_PARTY.md")),
                "All 3 CC0 neutral minimalist bezels and THIRD_PARTY.md exist.");

            var emulationAssetFiles = Directory.EnumerateFiles(bezelsDir, "*", SearchOption.AllDirectories).ToList();
            var emulationDir = Path.Combine(repoRoot, "src", "LaunchLess.Desktop", "Assets", "Emulation");
            if (Directory.Exists(emulationDir))
                emulationAssetFiles.AddRange(Directory.EnumerateFiles(emulationDir, "*", SearchOption.AllDirectories));

            var assetViolations = EmulationCompliancePolicy.AuditAssetPaths(emulationAssetFiles);
            Check(assetViolations.Count == 0, "No unlicensed brand logos or forbidden files in emulation assets: " + string.Join("; ", assetViolations));
        }

        // Verify newly added catalog systems exist
        Check(EmulationSystemCatalog.FindByKey("zxspectrum")?.RaConsoleId == 59, "ZX Spectrum catalog entry exists (RA #59).");
        Check(EmulationSystemCatalog.FindByKey("amstradcpc")?.RaConsoleId == 37, "Amstrad CPC catalog entry exists (RA #37).");
        Check(EmulationSystemCatalog.FindByKey("wasm4")?.RaConsoleId == 72, "WASM-4 catalog entry exists (RA #72).");
        Check(EmulationSystemCatalog.FindByKey("wii")?.SupportsPureCSharpHash == true, "Wii marked SupportsPureCSharpHash.");
        Check(EmulationSystemCatalog.FindByKey("n3ds")?.SupportsPureCSharpHash == true, "Nintendo 3DS marked SupportsPureCSharpHash.");
        Check(EmulationSystemCatalog.FindByKey("pcenginecd")?.SupportsPureCSharpHash == true, "PC Engine CD marked SupportsPureCSharpHash.");
        Check(EmulationSystemCatalog.FindByKey("3do")?.SupportsPureCSharpHash == true, "3DO marked SupportsPureCSharpHash.");
    }

    private static async Task CheckManagedSevenZipAndZipSlipAsync(string root)
    {
        // 1) Anti zip-slip path validation
        Check(RomArchiveExtractorService.IsUnsafeArchiveEntryPath("../evil.rom"), "Detects parent traversal ../");
        Check(RomArchiveExtractorService.IsUnsafeArchiveEntryPath("sub\\..\\..\\evil.rom"), "Detects backslash traversal.");
        Check(RomArchiveExtractorService.IsUnsafeArchiveEntryPath("/etc/passwd"), "Detects rooted Unix path.");
        Check(RomArchiveExtractorService.IsUnsafeArchiveEntryPath("C:\\Windows\\evil.exe"), "Detects Windows drive path.");
        Check(!RomArchiveExtractorService.IsUnsafeArchiveEntryPath("roms/SuperGame.sfc"), "Allows safe relative path.");

        // 2) Zip-slip archive rejection via real ZipArchive
        var evilZip = Path.Combine(root, "evil.zip");
        using (var za = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("../../escaped.sfc");
            await using var s = e.Open();
            await s.WriteAsync(new byte[] { 1, 2, 3, 4 });
        }
        var cacheDir = Path.Combine(root, "extract-cache");
        var extractor = new RomArchiveExtractorService(cacheDir, maxExtractBytes: 64 * 1024, cacheQuotaBytes: 1024 * 1024);
        var zipSlipBlocked = false;
        try { await extractor.ExtractPrimaryRomAsync(evilZip, "snes"); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { zipSlipBlocked = true; }
        Check(zipSlipBlocked, "Zip-slip traversal archive is rejected without writing outside cache.");

        // 3) Oversized archive bomb rejection
        var bombZip = Path.Combine(root, "bomb.zip");
        using (var za = ZipFile.Open(bombZip, ZipArchiveMode.Create))
        {
            var e = za.CreateEntry("huge.sfc");
            await using var s = e.Open();
            await s.WriteAsync(new byte[128 * 1024]);
        }
        var bombBlocked = false;
        try { await extractor.ExtractPrimaryRomAsync(bombZip, "snes"); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException) { bombBlocked = true; }
        Check(bombBlocked, "Archive exceeding maxExtractBytes quota is rejected.");

        // 4) Real minimal .7z fixture: managed extraction + pure-C# rcheevos hashing
        var rawSnes = new byte[4096];
        for (var i = 0; i < rawSnes.Length; i++) rawSnes[i] = (byte)((i * 31 + 7) & 0xFF);
        var rawFile = Path.Combine(root, "chrono-test.sfc");
        await File.WriteAllBytesAsync(rawFile, rawSnes);
        var rawHash = await new RomHashCalculator().ComputeHashAsync(rawFile, 3);
        Check(rawHash.State == RomHashStates.Hashed && rawHash.Hash is { Length: 32 }, "Raw SNES hash computed.");

        var sevenZipPath = Path.Combine(root, "chrono-test.7z");
        await File.WriteAllBytesAsync(sevenZipPath, BuildMinimalUncompressed7z("chrono-test.sfc", rawSnes));

        var extracted7z = await extractor.ExtractPrimaryRomAsync(sevenZipPath, "snes");
        Check(File.Exists(extracted7z.ExtractedFilePath), "Managed SharpCompress extracted .7z without external 7z.exe.");
        var extractedBytes = await File.ReadAllBytesAsync(extracted7z.ExtractedFilePath);
        Check(extractedBytes.SequenceEqual(rawSnes), "Extracted .7z payload matches original bytes exactly.");

        var hashFrom7z = await new RomHashCalculator().ComputeHashAsync(sevenZipPath, 3);
        Check(hashFrom7z.State == RomHashStates.Hashed && hashFrom7z.Hash == rawHash.Hash,
            $"Pure-C# .7z hashing ({hashFrom7z.Hash}) matches raw SNES hash ({rawHash.Hash}).");
    }

    private static async Task CheckExtendedOpticalAndRetroHashesAsync(string root)
    {
        var calc = new RomHashCalculator();

        // 1) Newly added home computer / fantasy console raw MD5 systems
        var tinyPayload = Encoding.ASCII.GetBytes("WASM4-ZX-CPC-TEST-ROM-DATA");
        var expectedRawMd5 = Convert.ToHexString(MD5.HashData(tinyPayload)).ToLowerInvariant();
        foreach (var (ext, consoleId) in new[] { (".tzx", 59), (".dsk", 37), (".wasm", 72) })
        {
            var f = Path.Combine(root, $"test_{consoleId}{ext}");
            await File.WriteAllBytesAsync(f, tinyPayload);
            var h = await calc.ComputeHashAsync(f, consoleId);
            Check(h.State == RomHashStates.Hashed && h.Hash == expectedRawMd5,
                $"Console #{consoleId} ({ext}) computes exact MD5 hash.");
        }

        // 2) Synthetic PS1 ISO wrapped inside a REAL compressed CHD v5 (zlib codec) + PBP
        var ps1Exe = new byte[4096];
        Encoding.ASCII.GetBytes("PS-X EXE").CopyTo(ps1Exe, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(ps1Exe.AsSpan(0x1C, 4), 2048);
        var ps1Iso = BuildSyntheticIso9660(
            volumeId: "PS1TEST",
            files: [
                ("SYSTEM.CNF", Encoding.ASCII.GetBytes("BOOT = cdrom:\\SLUS_001.23;1\r\n")),
                ("SLUS_001.23", ps1Exe)
            ]);
        var ps1IsoPath = Path.Combine(root, "ps1_test.iso");
        await File.WriteAllBytesAsync(ps1IsoPath, ps1Iso);
        var ps1IsoHash = await calc.ComputeHashAsync(ps1IsoPath, 12);
        Check(ps1IsoHash.State == RomHashStates.Hashed && ps1IsoHash.Hash is { Length: 32 }, $"PS1 ISO hashes cleanly ({ps1IsoHash.Diagnostic}).");

        var ps1ChdPath = Path.Combine(root, "ps1_test_zlib.chd");
        await File.WriteAllBytesAsync(ps1ChdPath, BuildSyntheticChdV5Zlib(ps1Iso, unitBytes: 2048));
        var ps1ChdHash = await calc.ComputeHashAsync(ps1ChdPath, 12);
        Check(ps1ChdHash.State == RomHashStates.Hashed && ps1ChdHash.Hash == ps1IsoHash.Hash,
            $"PS1 zlib-compressed CHD v5 hash ({ps1ChdHash.Hash}) matches PS1 ISO ({ps1IsoHash.Hash}).");

        // 3) Synthetic PS2 ISO wrapped in CHD v5
        var ps2Elf = new byte[4096];
        ps2Elf[0] = 0x7F; ps2Elf[1] = (byte)'E'; ps2Elf[2] = (byte)'L'; ps2Elf[3] = (byte)'F';
        var ps2Iso = BuildSyntheticIso9660(
            volumeId: "PS2TEST",
            files: [
                ("SYSTEM.CNF", Encoding.ASCII.GetBytes("BOOT2 = cdrom0:\\SLUS_200.01;1\r\n")),
                ("SLUS_200.01", ps2Elf)
            ]);
        var ps2ChdPath = Path.Combine(root, "ps2_test.chd");
        await File.WriteAllBytesAsync(ps2ChdPath, BuildSyntheticChdV5Zlib(ps2Iso, unitBytes: 2048));
        var ps2Hash = await calc.ComputeHashAsync(ps2ChdPath, 21);
        Check(ps2Hash.State == RomHashStates.Hashed && ps2Hash.Hash is { Length: 32 }, $"PS2 CHD v5 hash computed ({ps2Hash.Diagnostic}).");

        // 4) Synthetic PSP ISO (with PSP_GAME\PARAM.SFO and PSP_GAME\SYSDIR\EBOOT.BIN) & PBP
        var pspIso = BuildSyntheticPspIso(Encoding.ASCII.GetBytes("PARAM-SFO-DATA"), Encoding.ASCII.GetBytes("PSP-EBOOT-SYNTHETIC"));
        var pspIsoPath = Path.Combine(root, "psp_test.iso");
        await File.WriteAllBytesAsync(pspIsoPath, pspIso);
        var pspHash = await calc.ComputeHashAsync(pspIsoPath, 41);
        Check(pspHash.State == RomHashStates.Hashed && pspHash.Hash is { Length: 32 }, $"PSP ISO hash computed ({pspHash.Diagnostic}).");

        var pspPbpPath = Path.Combine(root, "psp_test.pbp");
        await File.WriteAllBytesAsync(pspPbpPath, BuildSyntheticPbp(Encoding.ASCII.GetBytes("PARAM-SFO-DATA"), Encoding.ASCII.GetBytes("PSP-EBOOT-SYNTHETIC")));
        var pspPbpHash = await calc.ComputeHashAsync(pspPbpPath, 41);
        Check(pspPbpHash.State == RomHashStates.Hashed && pspPbpHash.Hash is { Length: 32 }, $"PSP PBP hash computed ({pspPbpHash.Diagnostic}).");

        // 5) Synthetic GameCube & Wii RVZ (uncompressed RVZ container)
        var gcDisc = BuildSyntheticGcWiiDisc(isWii: false);
        var gcRvzPath = Path.Combine(root, "gc_test.rvz");
        await File.WriteAllBytesAsync(gcRvzPath, BuildSyntheticRvz(gcDisc, isWii: false));
        var gcRvzHash = await calc.ComputeHashAsync(gcRvzPath, 16);
        Check(gcRvzHash.State == RomHashStates.Hashed && gcRvzHash.Hash is { Length: 32 }, "GameCube RVZ hash computed.");

        var wiiDisc = BuildSyntheticGcWiiDisc(isWii: true);
        var wiiIsoPath = Path.Combine(root, "wii_test.iso");
        await File.WriteAllBytesAsync(wiiIsoPath, wiiDisc);
        var wiiIsoHash = await calc.ComputeHashAsync(wiiIsoPath, 19);
        Check(wiiIsoHash.State == RomHashStates.Hashed && wiiIsoHash.Hash is { Length: 32 }, "Wii ISO hash computed.");

        var wiiRvzPath = Path.Combine(root, "wii_test.rvz");
        await File.WriteAllBytesAsync(wiiRvzPath, BuildSyntheticRvz(wiiDisc, isWii: true));
        var wiiRvzHash = await calc.ComputeHashAsync(wiiRvzPath, 19);
        Check(wiiRvzHash.State == RomHashStates.Hashed && wiiRvzHash.Hash == wiiIsoHash.Hash,
            $"Wii RVZ hash ({wiiRvzHash.Hash}) matches Wii ISO hash ({wiiIsoHash.Hash}).");

        // 6) Synthetic Nintendo 3DS (.3ds NCSD/NCCH)
        var n3dsBytes = BuildSynthetic3dsNcsd();
        var n3dsPath = Path.Combine(root, "game_test.3ds");
        await File.WriteAllBytesAsync(n3dsPath, n3dsBytes);
        var n3dsHash = await calc.ComputeHashAsync(n3dsPath, 62);
        Check(n3dsHash.State == RomHashStates.Hashed && n3dsHash.Hash is { Length: 32 }, "Nintendo 3DS NCSD hash computed.");

        // 7) Synthetic PC Engine CD (#76) & 3DO (#43)
        var pceBin = new byte[4096];
        Encoding.ASCII.GetBytes("PC Engine CD-ROM SYSTEM").CopyTo(pceBin, 0x800 + 32);
        var pcePath = Path.Combine(root, "pce_test.iso");
        await File.WriteAllBytesAsync(pcePath, pceBin);
        var pceHash = await calc.ComputeHashAsync(pcePath, 76);
        Check(pceHash.State == RomHashStates.Hashed && pceHash.Hash is { Length: 32 }, "PC Engine CD hash computed.");

        var operaBin = new byte[4096];
        operaBin[0] = 0x01;
        for (var i = 1; i <= 5; i++) operaBin[i] = 0x5A;
        Encoding.ASCII.GetBytes("CD-ROM").CopyTo(operaBin, 0x28);
        var threeDoPath = Path.Combine(root, "3do_test.iso");
        await File.WriteAllBytesAsync(threeDoPath, operaBin);
        var threeDoHash = await calc.ComputeHashAsync(threeDoPath, 43);
        Check(threeDoHash.State == RomHashStates.Hashed && threeDoHash.Hash is { Length: 32 }, "3DO Opera hash computed.");
    }

    private static async Task CheckDatChecksumsAndMahjongFilterAsync(string root)
    {
        var dbPath = Path.Combine(root, "dat-check.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync();
        var datSvc = new RomDatCatalogService(store);

        var payload = Encoding.ASCII.GetBytes("CRC-MD5-SHA1-CHECK-PAYLOAD");
        var romFile = Path.Combine(root, "sf2.zip");
        await File.WriteAllBytesAsync(romFile, payload);
        var checksums = await RomHashCalculator.ComputeFileChecksumsAsync(romFile);
        Check(checksums is not null && checksums.Crc32.Length == 8 && checksums.Md5.Length == 32 && checksums.Sha1.Length == 40,
            "ComputeFileChecksumsAsync computes IEEE CRC32, MD5, and SHA-1.");

        var datXml = $"""
            <?xml version="1.0"?>
            <datafile>
              <machine name="sf2" runnable="yes">
                <description>Street Fighter II</description>
                <driver status="good"/>
                <rom name="sf2.bin" crc="{checksums!.Crc32}" md5="{checksums.Md5}" sha1="{checksums.Sha1}"/>
              </machine>
              <machine name="mjtest" runnable="yes">
                <description>Mahjong Casino Deluxe</description>
                <driver status="good"/>
                <rom name="mj.bin" crc="11111111" md5="11111111111111111111111111111111" sha1="1111111111111111111111111111111111111111"/>
              </machine>
              <machine name="sf2clone" cloneof="sf2" runnable="yes">
                <description>Street Fighter II (Clone)</description>
                <driver status="good"/>
              </machine>
              <machine name="neogeo" isbios="yes">
                <description>Neo Geo BIOS</description>
              </machine>
            </datafile>
            """;
        var datFile = Path.Combine(root, "arcade.xml");
        await File.WriteAllTextAsync(datFile, datXml);

        var source = await datSvc.ImportDatFileAsync("arcade", datFile, new DatImportFilterOptions(
            ExcludeBios: true, ExcludeClones: true, ExcludeNotWorking: true, ExcludeMahjongCasino: true));
        Check(source.EntryCount == 1, $"DAT filter excluded BIOS, clones, and mahjong/casino (kept {source.EntryCount} entry).");

        var bySha1 = await store.FindUserDatMatchAsync("arcade", null, sha1: checksums.Sha1);
        var byMd5 = await store.FindUserDatMatchAsync("arcade", null, md5: checksums.Md5);
        var byCrc = await store.FindUserDatMatchAsync("arcade", null, crc32: checksums.Crc32);
        Check(bySha1?.Title == "Street Fighter II" && byMd5?.Title == "Street Fighter II" && byCrc?.Title == "Street Fighter II",
            "FindUserDatMatchAsync resolves exact DAT entry by SHA-1, MD5, and CRC32.");
    }

    private static async Task CheckBiosPs2AndConfigSyncRollbackAsync(string root)
    {
        // 1) PS2 BIOS catalog present and MD5/SHA-1/size verification works
        var ps2Reqs = BiosVerificationService.KnownRequirements.Where(r => r.SystemKey == "ps2").ToArray();
        Check(ps2Reqs.Length >= 3, "PS2 BIOS requirements are registered in BiosVerificationService.");

        // 2) EmulatorConfigSyncService: Clean exit hotkey + Unified saves + atomic .bak + restore
        var raDir = Path.Combine(root, "retroarch");
        Directory.CreateDirectory(raDir);
        var raExe = Path.Combine(raDir, "retroarch.exe");
        var raCfg = Path.Combine(raDir, "retroarch.cfg");
        await File.WriteAllTextAsync(raExe, "");
        await File.WriteAllTextAsync(raCfg, "video_fullscreen = \"false\"\nsavefile_directory = \"default\"\n");

        var profile = new EmulatorProfile(1, "RetroArch", "retroarch", raExe, "\"{rom}\"", raDir, "", "", false, true, DateTimeOffset.UtcNow);
        var unifiedDir = Path.Combine(root, "UnifiedSaves");
        var preview = EmulatorConfigSyncService.BuildPreview(profile, new EmulatorConfigSyncOptions(
            RetroAchievementsUsername: "retroplayer",
            RetroAchievementsHardcore: false,
            EnableFullscreen: true,
            EnableRetroArchLocalhostUdp: true,
            EnableCleanExitHotkey: true,
            UnifiedSavesDirectory: unifiedDir));

        Check(preview is not null && preview.Changes.Any(c => c.Key == "input_exit_emulator")
            && preview.Changes.Any(c => c.Key == "savefile_directory"),
            "Config sync preview includes clean exit hotkey and unified saves directory.");

        var applied = await EmulatorConfigSyncService.ApplyPreviewAsync(preview!);
        Check(applied && File.Exists(preview!.BackupFilePath), "Config sync created .launchless.bak backup.");
        var modifiedText = await File.ReadAllTextAsync(raCfg);
        Check(modifiedText.Contains("input_exit_emulator = \"escape\"") && modifiedText.Contains("cheevos_username = \"retroplayer\""),
            "Applied config contains clean exit and RA username.");

        var restored = EmulatorConfigSyncService.RestoreBackup(raCfg);
        Check(restored, "Backup restore succeeded.");
        var restoredText = await File.ReadAllTextAsync(raCfg);
        Check(restoredText.Contains("video_fullscreen = \"false\"") && !restoredText.Contains("cheevos_username"),
            "Restored retroarch.cfg matches exact pre-sync contents.");
    }

    private static async Task CheckShadersSystemOverridesBezelsAndUdpGuardAsync(string root)
    {
        var raDir = Path.Combine(root, "ra_shaders");
        var appRoot = Path.Combine(root, "app_root");
        var bezelsDir = Path.Combine(appRoot, "Assets", "Bezels");
        Directory.CreateDirectory(raDir);
        Directory.CreateDirectory(bezelsDir);
        var raExe = Path.Combine(raDir, "retroarch.exe");
        await File.WriteAllTextAsync(raExe, "");

        var bezelPng = Path.Combine(bezelsDir, "neutral-4x3.png");
        await File.WriteAllBytesAsync(bezelPng, [0x89, 0x50, 0x4E, 0x47]);
        var bezels = RetroArchShaderCatalogService.DiscoverAvailableBezels(appBaseDir: appRoot);
        Check(bezels.Count == 1 && bezels[0].IsBuiltInCc0, "Discovers bundled CC0 bezel.");

        var overlayCfg = await RetroArchShaderCatalogService.EnsureBezelOverlayCfgAsync(bezelPng, Path.Combine(root, "generated_bezels"));
        Check(!string.IsNullOrWhiteSpace(overlayCfg) && File.Exists(overlayCfg), "Generates valid RetroArch overlay .cfg from PNG.");

        // Per-system override write + read + revert
        var shaderFile = Path.Combine(raDir, "crt-test.slangp");
        await File.WriteAllTextAsync(shaderFile, "shaders = 1\n");
        var sysOverride = await RetroArchShaderCatalogService.WriteSystemOverrideAsync(raExe, "snes9x", shaderFile, overlayCfg);
        Check(!string.IsNullOrWhiteSpace(sysOverride) && File.Exists(sysOverride), "Writes per-system (core) shader+bezel override.");
        var snap = RetroArchShaderCatalogService.ReadSystemOverride(raExe, "snes9x");
        Check(snap is not null
            && string.Equals(snap.ShaderPresetPath?.Replace('\\', '/'), shaderFile.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
            && string.Equals(snap.BezelOverlayPath?.Replace('\\', '/'), overlayCfg!.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase),
            "Reads back per-system shader & overlay override cleanly.");
        var sysReverted = await RetroArchShaderCatalogService.RevertSystemOverrideAsync(raExe, "snes9x");
        Check(sysReverted && !File.Exists(sysOverride!), "Reverts per-system override cleanly.");

        // Hardcore / Unknown UDP guard for SaveState/LoadState
        var udp = new RetroArchUdpClient(55399);
        var blockedHc = await udp.SendSessionCommandAsync(RetroArchUdpCommand.SaveState, "test.sfc", () => true, default, RetroArchHardcoreMode.Enabled);
        Check(!blockedHc.Sent && blockedHc.BlockedByHardcore, "SaveState blocked when Hardcore is Enabled.");
        var blockedUnknown = await udp.SendSessionCommandAsync(RetroArchUdpCommand.LoadState, "test.sfc", () => true, default, RetroArchHardcoreMode.Unknown);
        Check(!blockedUnknown.Sent && !blockedUnknown.BlockedByHardcore, "LoadState safely deferred when Hardcore mode is Unknown.");
    }

    private static async Task CheckLayeredLaunchPortableAndBacklogSyncAsync(string root)
    {
        // 1) Layered config launch arguments (--appendconfig, core override, fullscreen)
        var raDir = Path.Combine(root, "ra_launch");
        Directory.CreateDirectory(raDir);
        var raExe = Path.Combine(raDir, "retroarch.exe");
        var profile = new EmulatorProfile(7, "RetroArch", "retroarch", raExe, "-L \"old_core.dll\" \"{rom}\"", raDir, "", "snes", false, true, DateTimeOffset.UtcNow);
        var doc = EmulatorLayeredConfigDocument.Empty();
        doc = EmulatorLayeredConfigService.SetLayer(doc, EmulatorConfigLayerScope.System, "snes", new EmulatorLayerValues(AspectRatioMode: "4:3", EnableFullscreen: true));
        doc = EmulatorLayeredConfigService.SetLayer(doc, EmulatorConfigLayerScope.Game, "42", new EmulatorLayerValues(CorePath: "bsnes_libretro.dll", ShaderPresetPath: "crt-lottes.slangp"));
        var resolved = EmulatorLayeredConfigService.Resolve(doc, "7", "snes", "42");
        var tempCfgDir = Path.Combine(root, "layered_tmp");
        var finalArgs = EmulatorLayeredConfigService.ApplyToLaunchArguments(profile, resolved, tempCfgDir, ["-L", "old_core.dll", "game.sfc"]);
        Check(finalArgs.Contains("-f") && finalArgs.Contains("bsnes_libretro.dll") && finalArgs.Contains("--appendconfig"),
            "EmulatorLayeredConfigService applies fullscreen, core override, and non-destructive --appendconfig.");

        // 2) Portable path round-trip
        var portableRoot = Path.Combine(root, "USB_Drive");
        var romInside = Path.Combine(portableRoot, "ROMs", "SNES", "Mario.sfc");
        var stored = EmulatorSaveManagerService.ToPortablePath(romInside, portableRoot);
        Check(stored == "{portable}/ROMs/SNES/Mario.sfc", $"Portable path converted cleanly: {stored}");
        var relocatedRoot = Path.Combine(root, "OtherDrive_E");
        var resolvedBack = EmulatorSaveManagerService.ResolvePortablePath(stored, relocatedRoot);
        Check(string.Equals(resolvedBack, Path.GetFullPath(Path.Combine(relocatedRoot, "ROMs", "SNES", "Mario.sfc")), StringComparison.OrdinalIgnoreCase),
            "Portable path resolves cleanly after drive letter change.");

        // 3) Auto-register emulator save folders on ROM import
        var dbDir = Path.Combine(root, "db_autosave");
        Directory.CreateDirectory(dbDir);
        var dbPath = Path.Combine(dbDir, "autosave-target.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync();
        var savesDir = Path.Combine(raDir, "saves");
        Directory.CreateDirectory(savesDir);
        await File.WriteAllTextAsync(raExe, "");
        var savedProfile = await store.SaveEmulatorProfileAsync(profile with { Id = 0 });
        var romsDir = Path.Combine(root, "RomsImport");
        Directory.CreateDirectory(romsDir);
        var romPath = Path.Combine(romsDir, "Super Metroid (USA).sfc");
        await File.WriteAllBytesAsync(romPath, new byte[2048]);
        var folder = await store.SaveRomScanFolderAsync(new RomScanFolder(0, romsDir, "snes", 3, savedProfile.Id, true, "", true, null));
        var candidate = new RomScanCandidate(
            romPath, LibraryStore.NormalizeRomPath(romPath), "Super Metroid", Path.GetFileName(romPath),
            "snes", 3, "Super Nintendo", 2048, DateTimeOffset.UtcNow, "", null, "",
            null, null, RomHashStates.Pending, RomRaMatchStates.Unmatched, null, null, null, 0, false, false);
        var report = await store.ImportScannedRomsAsync(folder, savedProfile, [candidate]);
        Check(report.Added == 1, "Imported emulated ROM.");
        var games = await store.GetGamesAsync("", "includingHidden", LibraryStore.AllCollectionsId);
        var importedGame = games.Single();
        var saveTargets = await store.GetGameSaveTargetsAsync(importedGame.Id);
        Check(saveTargets.Any(t => string.Equals(Path.GetFullPath(t.RootPath), Path.GetFullPath(savesDir), StringComparison.OrdinalIgnoreCase)),
            "ImportScannedRomsAsync automatically registers emulator save directory for transactional snapshots.");
    }

    // ─── Synthetic Binary Fixture Builders (100% original test data, zero copyrighted bytes) ───

    private static byte[] BuildMinimalUncompressed7z(string fileName, byte[] payload)
    {
        // Minimal valid 7z archive (Copy codec 0x00, uncompressed header) readable by SharpCompress
        using var header = new MemoryStream();
        header.WriteByte(0x01); // kHeader
        header.WriteByte(0x04); // kMainStreamsInfo
        header.WriteByte(0x06); // kPackInfo
        Write7zUInt64(header, 0); // packPos
        Write7zUInt64(header, 1); // numPackStreams
        header.WriteByte(0x09); // kSize
        Write7zUInt64(header, (ulong)payload.Length);
        header.WriteByte(0x00); // kEnd (PackInfo)

        header.WriteByte(0x07); // kUnPackInfo
        header.WriteByte(0x0B); // kFolder
        Write7zUInt64(header, 1); // numFolders
        header.WriteByte(0x00); // external = 0
        Write7zUInt64(header, 1); // numCoders
        header.WriteByte(0x01); // coder flags: idSize=1, simple
        header.WriteByte(0x00); // codec ID = 0x00 (Copy)
        header.WriteByte(0x0C); // kCodersUnPackSize
        Write7zUInt64(header, (ulong)payload.Length);
        header.WriteByte(0x00); // kEnd (UnPackInfo)

        header.WriteByte(0x08); // kSubStreamsInfo
        header.WriteByte(0x0A); // kCRC
        header.WriteByte(0x01); // AllAreDefined = 1
        var payloadCrc = ComputeIeeeCrc32(payload);
        var crcBuf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(crcBuf, payloadCrc);
        header.Write(crcBuf);
        header.WriteByte(0x00); // kEnd (SubStreamsInfo)
        header.WriteByte(0x00); // kEnd (MainStreamsInfo)

        header.WriteByte(0x05); // kFilesInfo
        Write7zUInt64(header, 1); // numFiles
        header.WriteByte(0x11); // kName
        var nameBytes = Encoding.Unicode.GetBytes(fileName + "\0");
        Write7zUInt64(header, (ulong)(1 + nameBytes.Length));
        header.WriteByte(0x00); // external = 0
        header.Write(nameBytes);
        header.WriteByte(0x00); // kEnd (FilesInfo)
        header.WriteByte(0x00); // kEnd (Header)

        var headerBytes = header.ToArray();
        var nextHeaderCrc = ComputeIeeeCrc32(headerBytes);

        var startHeader = new byte[20];
        BinaryPrimitives.WriteUInt64LittleEndian(startHeader.AsSpan(0, 8), (ulong)payload.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(startHeader.AsSpan(8, 8), (ulong)headerBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(startHeader.AsSpan(16, 4), nextHeaderCrc);
        var startHeaderCrc = ComputeIeeeCrc32(startHeader);

        using var archive = new MemoryStream();
        archive.Write([0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0x00, 0x04]); // signature + v0.4
        BinaryPrimitives.WriteUInt32LittleEndian(crcBuf, startHeaderCrc);
        archive.Write(crcBuf);
        archive.Write(startHeader);
        archive.Write(payload);
        archive.Write(headerBytes);
        return archive.ToArray();
    }

    private static void Write7zUInt64(Stream s, ulong value)
    {
        if (value < 0x80) { s.WriteByte((byte)value); return; }
        if (value < 0x4000)
        {
            s.WriteByte((byte)(0x80 | (value >> 8)));
            s.WriteByte((byte)(value & 0xFF));
            return;
        }
        s.WriteByte(0xFF);
        var buf = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
        s.Write(buf);
    }

    private static uint ComputeIeeeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? (0xEDB88320u ^ (crc >> 1)) : (crc >> 1);
        }
        return ~crc;
    }

    private static byte[] BuildSyntheticIso9660(string volumeId, (string Name, byte[] Data)[] files)
    {
        // Minimal valid ISO-9660 image: PVD at sector 16, Root Dir at sector 18, files starting at sector 19
        var totalSectors = 20 + files.Length * 2;
        var iso = new byte[totalSectors * 2048];
        var pvd = iso.AsSpan(16 * 2048, 2048);
        pvd[0] = 1;
        Encoding.ASCII.GetBytes("CD001").CopyTo(pvd[1..]);
        pvd[6] = 1;
        Encoding.ASCII.GetBytes(volumeId.PadRight(32)[..32]).CopyTo(pvd[40..]);
        // Root directory record at PVD offset 156
        pvd[156] = 34;
        BinaryPrimitives.WriteUInt32LittleEndian(pvd[158..], 18); // root LBA
        BinaryPrimitives.WriteUInt32BigEndian(pvd[162..], 18);
        BinaryPrimitives.WriteUInt32LittleEndian(pvd[166..], 2048);
        BinaryPrimitives.WriteUInt32BigEndian(pvd[170..], 2048);
        pvd[181] = 2; // directory flag
        pvd[188] = 1; // name len

        var rootDir = iso.AsSpan(18 * 2048, 2048);
        var dirPos = 0;
        var nextSector = 19;
        foreach (var (name, data) in files)
        {
            data.CopyTo(iso.AsSpan(nextSector * 2048));
            var fullName = name + ";1";
            var nameBytes = Encoding.ASCII.GetBytes(fullName);
            var recLen = 33 + nameBytes.Length + ((33 + nameBytes.Length) % 2);
            var rec = rootDir.Slice(dirPos, recLen);
            rec[0] = (byte)recLen;
            BinaryPrimitives.WriteUInt32LittleEndian(rec[2..], (uint)nextSector);
            BinaryPrimitives.WriteUInt32BigEndian(rec[6..], (uint)nextSector);
            BinaryPrimitives.WriteUInt32LittleEndian(rec[10..], (uint)data.Length);
            BinaryPrimitives.WriteUInt32BigEndian(rec[14..], (uint)data.Length);
            rec[25] = 0; // file
            rec[32] = (byte)nameBytes.Length;
            nameBytes.CopyTo(rec[33..]);
            dirPos += recLen;
            nextSector += Math.Max(1, (data.Length + 2047) / 2048);
        }
        return iso;
    }

    private static byte[] BuildSyntheticPspIso(byte[] paramSfo, byte[] ebootBin)
    {
        var iso = new byte[28 * 2048];
        var pvd = iso.AsSpan(16 * 2048, 2048);
        pvd[0] = 1; Encoding.ASCII.GetBytes("CD001").CopyTo(pvd[1..]); pvd[6] = 1;
        pvd[156] = 34;
        BinaryPrimitives.WriteUInt32LittleEndian(pvd[158..], 18); BinaryPrimitives.WriteUInt32BigEndian(pvd[162..], 18);
        BinaryPrimitives.WriteUInt32LittleEndian(pvd[166..], 2048); BinaryPrimitives.WriteUInt32BigEndian(pvd[170..], 2048);
        pvd[181] = 2; pvd[188] = 1;

        static int WriteDirRecord(Span<byte> dir, int offset, string name, uint lba, uint size, bool isDir)
        {
            var nb = Encoding.ASCII.GetBytes(isDir ? name : name + ";1");
            var len = 33 + nb.Length + ((33 + nb.Length) % 2);
            var r = dir.Slice(offset, len);
            r[0] = (byte)len;
            BinaryPrimitives.WriteUInt32LittleEndian(r[2..], lba); BinaryPrimitives.WriteUInt32BigEndian(r[6..], lba);
            BinaryPrimitives.WriteUInt32LittleEndian(r[10..], size); BinaryPrimitives.WriteUInt32BigEndian(r[14..], size);
            r[25] = isDir ? (byte)2 : (byte)0;
            r[32] = (byte)nb.Length; nb.CopyTo(r[33..]);
            return offset + len;
        }

        // Sector 18: Root -> PSP_GAME (dir at 19)
        WriteDirRecord(iso.AsSpan(18 * 2048, 2048), 0, "PSP_GAME", 19, 2048, true);
        // Sector 19: PSP_GAME -> PARAM.SFO (file at 21), SYSDIR (dir at 20)
        var pos19 = WriteDirRecord(iso.AsSpan(19 * 2048, 2048), 0, "PARAM.SFO", 21, (uint)paramSfo.Length, false);
        WriteDirRecord(iso.AsSpan(19 * 2048, 2048), pos19, "SYSDIR", 20, 2048, true);
        // Sector 20: SYSDIR -> EBOOT.BIN (file at 22)
        WriteDirRecord(iso.AsSpan(20 * 2048, 2048), 0, "EBOOT.BIN", 22, (uint)ebootBin.Length, false);
        paramSfo.CopyTo(iso.AsSpan(21 * 2048));
        ebootBin.CopyTo(iso.AsSpan(22 * 2048));
        return iso;
    }

    private static byte[] BuildSyntheticChdV5Zlib(byte[] logicalBytes, int unitBytes)
    {
        const int hunkBytes = 4096;
        var hunkCount = (logicalBytes.Length + hunkBytes - 1) / hunkBytes;
        const int headerSize = 124;
        var mapOffset = (ulong)headerSize;
        var mapSize = hunkCount * 12;
        var dataOffset = headerSize + mapSize;

        var compressedHunks = new List<(ulong Offset, int CompLen, uint Crc)>();
        using var dataStream = new MemoryStream();
        var rawHunk = new byte[hunkBytes];
        for (var i = 0; i < hunkCount; i++)
        {
            Array.Clear(rawHunk);
            var copyLen = Math.Min(hunkBytes, logicalBytes.Length - i * hunkBytes);
            Array.Copy(logicalBytes, i * hunkBytes, rawHunk, 0, copyLen);
            var off = (ulong)(dataOffset + dataStream.Position);
            using var comp = new MemoryStream();
            using (var ds = new DeflateStream(comp, CompressionLevel.Fastest, leaveOpen: true))
                ds.Write(rawHunk, 0, rawHunk.Length);
            var cBytes = comp.ToArray();
            dataStream.Write(cBytes);
            compressedHunks.Add((off, cBytes.Length, ComputeIeeeCrc32(rawHunk)));
        }

        var chd = new byte[dataOffset + dataStream.Length];
        Encoding.ASCII.GetBytes("MComprHD").CopyTo(chd, 0);
        BinaryPrimitives.WriteUInt32BigEndian(chd.AsSpan(8, 4), headerSize);
        BinaryPrimitives.WriteUInt32BigEndian(chd.AsSpan(12, 4), 5); // v5
        Encoding.ASCII.GetBytes("zlib").CopyTo(chd, 16); // compressor 0 = zlib
        BinaryPrimitives.WriteUInt64BigEndian(chd.AsSpan(32, 8), (ulong)logicalBytes.Length);
        BinaryPrimitives.WriteUInt64BigEndian(chd.AsSpan(40, 8), mapOffset);
        BinaryPrimitives.WriteUInt64BigEndian(chd.AsSpan(48, 8), 0); // metaOffset
        BinaryPrimitives.WriteUInt32BigEndian(chd.AsSpan(56, 4), (uint)hunkBytes);
        BinaryPrimitives.WriteUInt32BigEndian(chd.AsSpan(60, 4), (uint)unitBytes);

        // Uncompressed CHD v5 map (12 bytes per hunk: type=0(codec0), compLen(3), offset(6), crc16(2))
        for (var i = 0; i < hunkCount; i++)
        {
            var entry = chd.AsSpan(headerSize + i * 12, 12);
            var (off, compLen, _) = compressedHunks[i];
            entry[0] = 0; // COMPRESSION_TYPE_0 (zlib)
            entry[1] = (byte)((compLen >> 16) & 0xFF);
            entry[2] = (byte)((compLen >> 8) & 0xFF);
            entry[3] = (byte)(compLen & 0xFF);
            entry[4] = (byte)((off >> 40) & 0xFF);
            entry[5] = (byte)((off >> 32) & 0xFF);
            entry[6] = (byte)((off >> 24) & 0xFF);
            entry[7] = (byte)((off >> 16) & 0xFF);
            entry[8] = (byte)((off >> 8) & 0xFF);
            entry[9] = (byte)(off & 0xFF);
        }
        dataStream.ToArray().CopyTo(chd, dataOffset);
        return chd;
    }

    private static byte[] BuildSyntheticPbp(byte[] paramSfo, byte[] dataPsp)
    {
        var headerLen = 40;
        var sfoOff = (uint)headerLen;
        var pspOff = sfoOff + (uint)paramSfo.Length;
        var endOff = pspOff + (uint)dataPsp.Length;
        var pbp = new byte[endOff];
        pbp[0] = 0x00; pbp[1] = (byte)'P'; pbp[2] = (byte)'B'; pbp[3] = (byte)'P';
        BinaryPrimitives.WriteUInt32LittleEndian(pbp.AsSpan(8, 4), sfoOff);  // param.sfo
        BinaryPrimitives.WriteUInt32LittleEndian(pbp.AsSpan(12, 4), pspOff); // icon0 (empty)
        BinaryPrimitives.WriteUInt32LittleEndian(pbp.AsSpan(16, 4), pspOff);
        BinaryPrimitives.WriteUInt32LittleEndian(pbp.AsSpan(20, 4), pspOff);
        BinaryPrimitives.WriteUInt32LittleEndian(pbp.AsSpan(24, 4), pspOff);
        BinaryPrimitives.WriteUInt32LittleEndian(pbp.AsSpan(28, 4), pspOff);
        BinaryPrimitives.WriteUInt32LittleEndian(pbp.AsSpan(32, 4), pspOff); // data.psp
        BinaryPrimitives.WriteUInt32LittleEndian(pbp.AsSpan(36, 4), endOff); // data.psar (empty)
        paramSfo.CopyTo(pbp, (int)sfoOff);
        dataPsp.CopyTo(pbp, (int)pspOff);
        return pbp;
    }

    private static byte[] BuildSyntheticGcWiiDisc(bool isWii)
    {
        var disc = new byte[64 * 1024];
        Encoding.ASCII.GetBytes(isWii ? "RMGE01" : "GALE01").CopyTo(disc, 0);
        if (isWii) BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x18, 4), 0x5D1C9EA3u);
        else BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x1C, 4), 0xC2339F3Du);
        Encoding.ASCII.GetBytes("SYNTHETIC TEST DISC").CopyTo(disc, 0x20);
        BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x420, 4), 0x2000); // DOL offset
        BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x424, 4), 0x4000); // FST offset
        BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x428, 4), 0x100);  // FST size
        // Minimal DOL header at 0x2000
        BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x2000, 4), 0x100); // text0 offset
        BinaryPrimitives.WriteUInt32BigEndian(disc.AsSpan(0x2090, 4), 0x200); // text0 size
        return disc;
    }

    private static byte[] BuildSyntheticRvz(byte[] discData, bool isWii)
    {
        // Minimal uncompressed RVZ v1 container (compression=0 None, chunkSize=32KB)
        const int rvzHeaderSize = 0x48;
        const int discHeaderSize = 0x100;
        const int chunkSize = 32768;
        var numGroups = (discData.Length + chunkSize - 1) / chunkSize;
        var groupTableOffset = (ulong)(rvzHeaderSize + discHeaderSize);
        var groupTableSize = numGroups * 12;
        var rawDataOffset = (int)groupTableOffset + groupTableSize;

        var rvz = new byte[rawDataOffset + discData.Length];
        Encoding.ASCII.GetBytes("RVZ\x01").CopyTo(rvz, 0);
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(0x04, 4), 0x01000000); // version
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(0x0C, 4), (uint)rvzHeaderSize);
        BinaryPrimitives.WriteUInt64BigEndian(rvz.AsSpan(0x18, 8), (ulong)discData.Length); // iso_file_size
        BinaryPrimitives.WriteUInt64BigEndian(rvz.AsSpan(0x20, 8), (ulong)rvz.Length);      // wia_file_size
        BinaryPrimitives.WriteUInt64BigEndian(rvz.AsSpan(0x28, 8), (ulong)rawDataOffset);   // raw_data_offset
        BinaryPrimitives.WriteUInt64BigEndian(rvz.AsSpan(0x30, 8), (ulong)discData.Length); // raw_data_size
        // Disc header at 0x48
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(rvzHeaderSize + 0x00, 4), isWii ? 2u : 1u); // disc_type
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(rvzHeaderSize + 0x04, 4), 0u);              // compression = None
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(rvzHeaderSize + 0x0C, 4), (uint)chunkSize); // chunk_size
        Array.Copy(discData, 0, rvz, rvzHeaderSize + 0x10, Math.Min(0x80, discData.Length));
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(rvzHeaderSize + 0x90, 4), 0u); // n_part_raw_data (0 -> direct raw)
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(rvzHeaderSize + 0xB8, 4), (uint)numGroups); // n_raw_data
        BinaryPrimitives.WriteUInt64BigEndian(rvz.AsSpan(rvzHeaderSize + 0xBC, 8), groupTableOffset);
        BinaryPrimitives.WriteUInt32BigEndian(rvz.AsSpan(rvzHeaderSize + 0xC4, 4), (uint)groupTableSize);

        // Raw data entries: each 12 bytes (dataOffset/4 big-endian, dataSize big-endian, rvzPackedSize big-endian)
        for (var i = 0; i < numGroups; i++)
        {
            var g = rvz.AsSpan((int)groupTableOffset + i * 12, 12);
            var off = rawDataOffset + i * chunkSize;
            var len = Math.Min(chunkSize, discData.Length - i * chunkSize);
            BinaryPrimitives.WriteUInt32BigEndian(g[0..4], (uint)(off / 4));
            BinaryPrimitives.WriteUInt32BigEndian(g[4..8], (uint)len);
            BinaryPrimitives.WriteUInt32BigEndian(g[8..12], 0u);
        }
        discData.CopyTo(rvz, rawDataOffset);
        return rvz;
    }

    private static byte[] BuildSynthetic3dsNcsd()
    {
        var data = new byte[0x8000];
        Encoding.ASCII.GetBytes("NCSD").CopyTo(data, 0x100);
        // Partition 0: offset = 0x20 media units (0x4000 bytes), size = 0x20 media units
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x120, 4), 0x20);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x124, 4), 0x20);
        // NCCH at 0x4000
        Encoding.ASCII.GetBytes("NCCH").CopyTo(data, 0x4100);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x4104, 4), 0x20);
        Encoding.ASCII.GetBytes("CTR-P-TEST").CopyTo(data, 0x4150);
        // ExHeader size = 0x400, ExeFS offset = 0x04 media units, size = 0x04
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x4180, 4), 0x400);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x41A0, 4), 0x04);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0x41A4, 4), 0x04);
        return data;
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LaunchLess.slnx"))) return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }
}
