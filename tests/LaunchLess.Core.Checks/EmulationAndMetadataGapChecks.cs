using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Models.Emulation;
using LaunchLess.Desktop.Services.Emulation;
using LaunchLess.Desktop.Services.Metadata;
using Microsoft.Data.Sqlite;

internal static partial class Program
{
    private static async Task RunEmulationAndMetadataGapChecksAsync()
    {
        var root = Directory.CreateTempSubdirectory("launchless-gap-checks-");
        try
        {
            var dbPath = Path.Combine(root.FullName, "library.db");
            var store = new LibraryStore(dbPath);
            await store.InitializeAsync();

            // ---- R1: Hardcore detection, guards & reversible shader overrides ----
            var raDir = Path.Combine(root.FullName, "RetroArch");
            Directory.CreateDirectory(raDir);
            var raExe = Path.Combine(raDir, "retroarch.exe");
            await File.WriteAllTextAsync(raExe, "fake-exe");
            var shaderFile = Path.Combine(raDir, "crt.slangp");
            await File.WriteAllTextAsync(shaderFile, "shaders = 1");

            var cfgHardcore = Path.Combine(raDir, "hc.cfg");
            await File.WriteAllTextAsync(cfgHardcore, "cheevos_enable = \"true\"\ncheevos_hardcore_mode_enable = \"true\"\n");
            var cfgSoftcore = Path.Combine(raDir, "sc.cfg");
            await File.WriteAllTextAsync(cfgSoftcore, "cheevos_enable = \"true\"\ncheevos_hardcore_mode_enable = \"false\"\n");
            var cfgInclude = Path.Combine(raDir, "inc.cfg");
            await File.WriteAllTextAsync(cfgInclude, "#include \"other.cfg\"\ncheevos_enable = \"true\"\n");

            Check(RetroArchUdpClient.ReadHardcoreModeFromConfig(cfgHardcore) == RetroArchHardcoreMode.Enabled, "Detects RetroArch Hardcore enabled.");
            Check(RetroArchUdpClient.ReadHardcoreModeFromConfig(cfgSoftcore) == RetroArchHardcoreMode.Disabled, "Detects RetroArch Softcore/disabled.");
            Check(RetroArchUdpClient.ReadHardcoreModeFromConfig(cfgInclude) == RetroArchHardcoreMode.Unknown, "Marks config with #include as Unknown Hardcore mode.");

            var hcGuard = RetroArchUdpClient.EvaluateHardcoreRestriction(RetroArchUdpCommand.LoadState, RetroArchHardcoreMode.Enabled);
            var unkGuard = RetroArchUdpClient.EvaluateHardcoreRestriction(RetroArchUdpCommand.LoadState, RetroArchHardcoreMode.Unknown);
            var okGuard = RetroArchUdpClient.EvaluateHardcoreRestriction(RetroArchUdpCommand.PauseToggle, RetroArchHardcoreMode.Enabled);
            Check(hcGuard.Blocked && !hcGuard.RequiresWarning, "LoadState is blocked under confirmed Hardcore.");
            Check(!unkGuard.Blocked && unkGuard.RequiresWarning, "LoadState requires warning under unknown Hardcore mode.");
            Check(!okGuard.Blocked && !okGuard.RequiresWarning, "PauseToggle remains permitted under Hardcore.");

            // Reversible per-core/game shader override + external modification detection
            var overridePath = RetroArchShaderCatalogService.ResolveGameOverridePath(raExe, "snes9x", "SuperMetroid");
            Directory.CreateDirectory(Path.GetDirectoryName(overridePath)!);
            await File.WriteAllTextAsync(overridePath, "audio_volume = \"-3.0\"\n");
            var beforeSnap = RetroArchShaderCatalogService.ReadGameOverride(raExe, "snes9x", "SuperMetroid");
            await RetroArchShaderCatalogService.WriteGameOverrideAsync(raExe, "snes9x", "SuperMetroid", shaderFile, null, expectedFingerprint: beforeSnap.FileFingerprint);
            var afterSnap = RetroArchShaderCatalogService.ReadGameOverride(raExe, "snes9x", "SuperMetroid");
            Check(afterSnap.ShaderPresetPath == shaderFile && afterSnap.HasBackup, "Game shader override writes preset and preserves .launchless.bak.");

            // Conflict check if fingerprint is stale
            var conflictCaught = false;
            try
            {
                await RetroArchShaderCatalogService.WriteGameOverrideAsync(raExe, "snes9x", "SuperMetroid", shaderFile, null, expectedFingerprint: "STALE");
            }
            catch (InvalidOperationException) { conflictCaught = true; }
            Check(conflictCaught, "External edit between preview and apply is detected via fingerprint.");

            var reverted = await RetroArchShaderCatalogService.RevertGameOverrideAsync(raExe, "snes9x", "SuperMetroid", expectedFingerprint: afterSnap.FileFingerprint);
            var postRevert = await File.ReadAllTextAsync(overridePath);
            Check(reverted && postRevert.Contains("audio_volume", StringComparison.Ordinal) && !postRevert.Contains("video_shader", StringComparison.Ordinal),
                "Reverting shader override restores unrelated user settings cleanly.");

            // ---- R2: Layered reversible config (Profile -> System -> Game) ----
            var layers = EmulatorLayeredConfigDocument.Empty();
            layers = EmulatorLayeredConfigService.SetLayer(layers, EmulatorConfigLayerScope.Profile, "retroarch", new EmulatorLayerValues(null, "4:3", true, "xbox", null));
            layers = EmulatorLayeredConfigService.SetLayer(layers, EmulatorConfigLayerScope.System, "snes", new EmulatorLayerValues("snes9x.dll", "core", null, null, null));
            layers = EmulatorLayeredConfigService.SetLayer(layers, EmulatorConfigLayerScope.Game, "game:42", new EmulatorLayerValues(null, "16:9", false, null, shaderFile));
            await EmulatorLayeredConfigService.SaveAsync(store, layers);

            var reloadedLayers = await EmulatorLayeredConfigService.LoadAsync(store);
            var resolvedGame = EmulatorLayeredConfigService.Resolve(reloadedLayers, "retroarch", "snes", "game:42");
            Check(resolvedGame.Effective.AspectRatioMode == "16:9"
                && resolvedGame.Effective.EnableFullscreen == false
                && resolvedGame.Effective.CorePath == "snes9x.dll"
                && resolvedGame.Effective.ControllerMappingProfile == "xbox",
                "Layered config resolves Game > System > Profile precedence accurately.");

            var afterRevertGame = EmulatorLayeredConfigService.RevertLayer(reloadedLayers, EmulatorConfigLayerScope.Game, "game:42");
            var resolvedAfterRevert = EmulatorLayeredConfigService.Resolve(afterRevertGame, "retroarch", "snes", "game:42");
            Check(resolvedAfterRevert.Effective.AspectRatioMode == "core" && resolvedAfterRevert.Effective.EnableFullscreen == true,
                "Reverting Game layer restores System/Profile inherited values without touching other scopes.");

            // ---- R3: Retro scraping review, edition parsing, separation & local media links ----
            var edUsa = RetroScrapingReviewService.ParseEditionFromFileName("Chrono Trigger (USA) (Rev 1) (Disc 1).chd");
            var edHack = RetroScrapingReviewService.ParseEditionFromFileName("Chrono Trigger (USA) [Hack].sfc");
            Check(edUsa.CleanTitle == "Chrono Trigger" && edUsa.Region == "USA" && edUsa.DiscLabel == "Disc 1" && edUsa.Variant == "Rev 1",
                "Parses clean title, region, variant and disc from retro ROM filename.");
            Check(edHack.IsHackOrPatch && !edUsa.IsHackOrPatch, "Distinguishes hack/patch ROMs from retail editions.");

            var itemA = new RetroScrapingReviewItem(1, "ct-usa.sfc", "snes", edUsa, RetroArcadeRelation.Parent, null, 0, null, null, [MetadataImageRole.Cover], "ScreenScraper", null, false);
            var itemB = new RetroScrapingReviewItem(2, "ct-hack.sfc", "snes", edHack, RetroArcadeRelation.Clone, "ct-usa", 3, null, null, [], null, null, false);
            Check(RetroScrapingReviewService.ShouldKeepSeparate(itemA, itemB), "Keeps arcade parent/clone and hack/retail editions separate.");
            Check(RetroScrapingReviewService.FilterItems([itemA, itemB], RetroScrapingReviewFilter.NoMatch).Count == 1, "NoMatch filter works.");
            Check(RetroScrapingReviewService.FilterItems([itemA, itemB], RetroScrapingReviewFilter.MultipleEditions).Count == 1, "MultipleEditions filter works.");
            Check(RetroScrapingReviewService.FilterItems([itemA, itemB], RetroScrapingReviewFilter.MissingMedia).Count == 1, "MissingMedia filter works.");
            Check(RetroScrapingReviewService.FilterItems([itemA, itemB], RetroScrapingReviewFilter.PendingRetry).Count == 1, "PendingRetry filter works.");

            var snapFile = Path.Combine(root.FullName, "ct.mp4");
            await File.WriteAllBytesAsync(snapFile, [0x00, 0x00, 0x00, 0x18]);
            Check(RetroScrapingReviewService.ShouldAnimateSnapPreview(snapFile, highContrast: false, reducedMotion: false)
                && !RetroScrapingReviewService.ShouldAnimateSnapPreview(snapFile, highContrast: false, reducedMotion: true),
                "Local snap video preview respects reduced motion preference.");

            var manualFile = Path.Combine(root.FullName, "ct.pdf");
            await File.WriteAllTextAsync(manualFile, "%PDF-1.4");
            var romFake = Path.Combine(root.FullName, "SuperMetroid.sfc");
            await File.WriteAllBytesAsync(romFake, [1, 2, 3, 4]);
            await RetroScrapingReviewService.SaveLocalMediaLinkAsync(store, romFake, manualFile, snapFile);
            var loadedLinks = await RetroScrapingReviewService.LoadLocalMediaLinksAsync(store);
            Check(loadedLinks.TryGetValue(romFake, out var link) && link.LocalManualPdfPath == manualFile && link.LocalSnapMediaPath == snapFile,
                "Local manual PDF and snap video links persist cleanly per ROM.");

            // ---- R4 & R5: Save states detailed scan, shared memcards, compatibility, resume args & DuckStation ----
            var statesDir = Path.Combine(raDir, "states");
            Directory.CreateDirectory(statesDir);
            var exactState = Path.Combine(statesDir, "SuperMetroid.state1");
            var ambigState = Path.Combine(statesDir, "SuperMetroid_Redux.state2");
            await File.WriteAllBytesAsync(exactState, [9, 8, 7, 6]);
            await File.WriteAllBytesAsync(ambigState, [5, 4, 3, 2]);
            var coreFile = Path.Combine(raDir, "snes9x_libretro.dll");
            await File.WriteAllTextAsync(coreFile, "core");

            var raProfile = new EmulatorProfile(1, "RetroArch", "retroarch", raExe, "-L \"" + coreFile + "\" \"{rom}\"", raDir, coreFile, "snes", true, true, DateTimeOffset.UtcNow);
            var detailedRa = EmulatorSaveManagerService.ScanSaveStatesDetailed(raProfile, romFake);
            Check(detailedRa.Assigned.Count == 1 && detailedRa.UnassignedOrAmbiguous.Count == 1,
                "ScanSaveStatesDetailed separates exact-match ROM states from ambiguous/unassigned states.");

            var compatOk = EmulatorSaveManagerService.EvaluateCompatibility(detailedRa.Assigned[0], raProfile, romFake, RetroArchHardcoreMode.Disabled);
            var compatHc = EmulatorSaveManagerService.EvaluateCompatibility(detailedRa.Assigned[0], raProfile, romFake, RetroArchHardcoreMode.Enabled);
            Check(compatOk.Status == SaveStateCompatibilityStatus.Compatible && compatOk.CanDirectResume, "Compatible RetroArch state allows direct resume.");
            Check(compatHc.Status == SaveStateCompatibilityStatus.BlockedByHardcore && !compatHc.CanDirectResume, "Hardcore blocks direct state resume.");

            var raResumeArgs = EmulatorSaveManagerService.BuildResumeLaunchArguments(raProfile, romFake, detailedRa.Assigned[0], Path.Combine(root.FullName, "tmp-cfg"));
            Check(raResumeArgs is not null && raResumeArgs.Contains("--appendconfig"), "RetroArch resume builds non-destructive --appendconfig launch args.");

            // DuckStation adapter (R5)
            var duckDir = Path.Combine(root.FullName, "DuckStation");
            Directory.CreateDirectory(Path.Combine(duckDir, "bios"));
            Directory.CreateDirectory(Path.Combine(duckDir, "memcards"));
            Directory.CreateDirectory(Path.Combine(duckDir, "savestates"));
            var duckExe = Path.Combine(duckDir, "duckstation-qt-x64-ReleaseLTCG.exe");
            await File.WriteAllTextAsync(duckExe, "duck");
            var sharedMcd = Path.Combine(duckDir, "memcards", "shared_card_1.mcd");
            await File.WriteAllBytesAsync(sharedMcd, [0x4D, 0x43]);
            var disc1 = Path.Combine(root.FullName, "FF7 (Disc 1).chd");
            await File.WriteAllBytesAsync(disc1, [1, 2, 3]);
            var m3uPath = Path.Combine(root.FullName, "FF7.m3u");
            await File.WriteAllTextAsync(m3uPath, "FF7 (Disc 1).chd\nFF7 (Disc 2).chd\n");
            var duckState = Path.Combine(duckDir, "savestates", "FF7.sav");
            await File.WriteAllBytesAsync(duckState, [0x44, 0x55, 0x43, 0x43, 0x01, 0x02]); // DUCC magic

            var duckProfile = new EmulatorProfile(2, "DuckStation", "duckstation", duckExe, "-batch -fullscreen \"{rom}\"", duckDir, "", "ps1", true, true, DateTimeOffset.UtcNow);
            var duckReport = DuckStationAdapterService.InspectReadiness(duckProfile, m3uPath);
            Check(duckReport.ExecutablePresent && duckReport.IsMultiDiscPlaylist && duckReport.MissingPlaylistDiscs.Count == 1
                && duckReport.SharedMemoryCards.Count == 1 && duckReport.AssignedSaveStates.Count == 1
                && !duckReport.Capabilities.SupportsLiveUdpOverlay && duckReport.Capabilities.SupportsDirectSaveStateResume,
                "DuckStation adapter validates executable, multi-disc .m3u missing discs, shared .mcd memory cards, DUCC save states, and capability bounds.");

            var duckResumeArgs = DuckStationAdapterService.BuildLaunchArguments(duckProfile, m3uPath, duckReport.AssignedSaveStates[0]);
            Check(duckResumeArgs.Contains("-resume-state") && duckResumeArgs.Contains(duckState),
                "DuckStation adapter builds -resume-state CLI launch arguments for DUCC save states.");

            Check(EmulationSupportMatrix.ForOperatingSystem("Windows").Count >= 5
                && EmulationSupportMatrix.ForOperatingSystem("Linux").Count >= 2,
                "EmulationSupportMatrix reports explicit Windows and Linux engine coverage.");

            // ---- M2: Resumable metadata batch checkpoint ----
            var cp = new MetadataBatchCheckpoint("batch01", [10, 20, 30], ["Description", "Cover"], true, 0, 3, ["IGDB"], DateTimeOffset.UtcNow);
            await MetadataBatchCheckpointService.SaveAsync(store, cp);
            var afterOne = await MetadataBatchCheckpointService.MarkCompletedAsync(store, 10);
            Check(afterOne is not null && afterOne.RemainingGameIds.SequenceEqual([20, 30]) && afterOne.CompletedCount == 1,
                "MetadataBatchCheckpointService persists and advances resumable batch queues.");
            await MetadataBatchCheckpointService.ClearAsync(store);
            Check(await MetadataBatchCheckpointService.LoadAsync(store) is null, "Cleared metadata batch checkpoint returns null.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
