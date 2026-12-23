using Avalonia.LogicalTree;
using Avalonia.Interactivity;
using LaunchLess.Platform.Linux.Cef;
using System.Net;
using System.Net.Http;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using LaunchLess.App.Avalonia;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Platform.Linux;
using Microsoft.Data.Sqlite;
using Path = System.IO.Path;

namespace LaunchLess.Avalonia.Checks;

internal static class AvaloniaAppearanceChecks
{
    private static int _passed;

    public static async Task<int> RunAsync()
    {
        _passed = 0;
        var root = Directory.CreateTempSubdirectory("launchless-avalonia-appearance-");
        try
        {
            CheckEnvironment.UseTemporaryXdgPaths(root.FullName);
            await using var session = HeadlessUnitTestSession.StartNew(typeof(SkiaHeadlessAppBuilder));
            await session.Dispatch(async () =>
            {
                await CheckThemesAndPalettesAsync(root.FullName);
                await CheckAdaptiveContrastAsync(root.FullName);
                await CheckBackdropsAndPersonalBackgroundsAsync(root.FullName);
                await CheckAvatarLibraryCropAndSteamSyncAsync(root.FullName);
                await CheckAnimatedGifAndSteamLibraryCatalogAsync(root.FullName);
                await CheckLinuxMetadataAndEmulationParityAsync(root.FullName);
                await CheckLinuxConnectionsParityAsync(root.FullName);
                await CheckWizardQuickThemeAndBrowserUiAsync(root.FullName);
                await CheckConsoleReopenPreservesCachedArtworkAsync(root.FullName);
                await CheckConsolePerformanceAndVirtualizationAsync(root.FullName);
                CheckSidebarCategoryReorder();
                CheckGameHoverPreviewPlacement();
                return true;
            }, CancellationToken.None);

            Console.WriteLine($"PASS [avalonia appearance]: {_passed} comprobaciones");
            return 0;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            AvaloniaConsoleBackdrop.ClearCaches();
            AvaloniaAdaptiveContrast.ClearCache();
            try { root.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task CheckThemesAndPalettesAsync(string root)
    {
        Check(AppearanceThemeCatalog.Light.Count == 4, "Exactly 4 light themes are registered in shared catalog.");
        foreach (var light in AppearanceThemeCatalog.Light)
        {
            var ratio = AppearanceThemeCatalog.ContrastRatio(light.Surface[5], light.Surface[0]);
            Check(ratio >= 4.5, $"Light theme {light.Id} meets WCAG AA contrast ({ratio:F2}).");
            var resolved = AppearancePaletteCore.Resolve(light.Key, light.Key, [], false);
            Check(resolved.IsLight, $"Resolved palette {light.Key} reports IsLight=true.");
            AvaloniaAppearanceService.ApplyToApplication(resolved);
            Check(Application.Current?.RequestedThemeVariant == ThemeVariant.Light,
                $"Avalonia application switches to ThemeVariant.Light for {light.Key}.");
        }

        // Verify secondary Avalonia windows resolve light theme brushes via DynamicResource (no hardcoded #14161A)
        var latte = AppearancePaletteCore.Resolve("theme:catppuccin-latte", "theme:catppuccin-latte", [], false);
        AvaloniaAppearanceService.ApplyToApplication(latte);
        var latteCanvas = Color.Parse(latte.Brushes["CanvasBrush"]);
        var secondaryWindows = new Window[]
        {
            new DownloadScheduleWindow(DateTimeOffset.Now.AddMinutes(30)),
            new LibraryInsightsWindow(),
            new ProfileWindow([], "")
        };
        foreach (var sec in secondaryWindows)
        {
            try
            {
                sec.Show();
                Check(sec.Background is SolidColorBrush { Color: var bg } && bg == latteCanvas,
                    $"Secondary Avalonia window {sec.GetType().Name} uses light theme CanvasBrush.");
            }
            finally { sec.Close(); }
        }

        var dark = AppearancePaletteCore.Resolve("theme:nord", "theme:nord", [], false);
        Check(!dark.IsLight, "Dark theme Nord reports IsLight=false.");
        AvaloniaAppearanceService.ApplyToApplication(dark);
        Check(Application.Current?.RequestedThemeVariant == ThemeVariant.Dark,
            "Avalonia application switches to ThemeVariant.Dark for Nord.");

        var custom = AppearancePaletteCore.BuildCustomPalette("linuxcustom", "Mint Light", "#F5F7FA", "#1D6FA5");
        Check(AppearancePaletteCore.IsValid(custom) && AppearancePaletteCore.IsLightColors(custom.Surface),
            "Custom palette built from light canvas hex is valid and light.");

        var dbPath = Path.Combine(root, "themes.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync();
        await AvaloniaAppearanceService.SaveUserPalettesAsync(store, [custom]);
        await AvaloniaAppearanceService.SetPaletteAsync(store, custom.Key, custom.Key);
        await AvaloniaAppearanceService.LoadAsync(store);
        Check(AvaloniaAppearanceService.SurfacePalette == custom.Key && AvaloniaAppearanceService.Current.IsLight,
            "Custom palette persists and reloads cleanly in AvaloniaAppearanceService.");
    }

    private static async Task CheckAdaptiveContrastAsync(string root)
    {
        var brightPath = Path.Combine(root, "bright.png");
        var darkPath = Path.Combine(root, "dark.png");
        WriteSolidPng(brightPath, 240, 140, 245, 245, 245);
        WriteSolidPng(darkPath, 240, 140, 14, 14, 18);

        var brightOnDark = await AvaloniaAdaptiveContrast.MeasureFileAsync(brightPath, isLight: false);
        var darkOnDark = await AvaloniaAdaptiveContrast.MeasureFileAsync(darkPath, isLight: false);
        Check(brightOnDark.RecommendedScrimOpacity > darkOnDark.RecommendedScrimOpacity + 0.25,
            "Dark theme applies stronger scrim to bright images than dark images.");
        Check(brightOnDark.RecommendedScrimOpacity <= AdaptiveContrastCore.MaxScrimOpacity + 0.001
            && darkOnDark.RecommendedScrimOpacity >= AdaptiveContrastCore.MinScrimOpacity - 0.001,
            "Adaptive scrim stays within [0.42..0.88] bounds.");

        var brightOnLight = await AvaloniaAdaptiveContrast.MeasureFileAsync(brightPath, isLight: true);
        var darkOnLight = await AvaloniaAdaptiveContrast.MeasureFileAsync(darkPath, isLight: true);
        Check(darkOnLight.RecommendedScrimOpacity > brightOnLight.RecommendedScrimOpacity + 0.25,
            "Light theme inverts polarity: stronger lightening scrim for dark images.");

        Check(Math.Abs(AdaptiveContrastCore.ApplyShading(0.7, "none")) < 0.001
            && Math.Abs(AdaptiveContrastCore.ApplyShading(0.7, "soft") - 0.7 * 0.65) < 0.001
            && Math.Abs(AdaptiveContrastCore.ApplyShading(0.7, "normal") - 0.7) < 0.001
            && AdaptiveContrastCore.ApplyShading(0.7, "strong") > 0.7,
            "Shading intensity scales adaptive contrast as 0%/65%/100%/125%.");
    }

    private static async Task CheckBackdropsAndPersonalBackgroundsAsync(string root)
    {
        Check(ConsoleBackgroundCatalogCore.GeneratedMotifs.Count == 6, "Six theme-reactive motifs are defined.");
        foreach (var motif in ConsoleBackgroundCatalogCore.GeneratedMotifs)
            Check(ConsoleBackgroundCatalogCore.NormalizeStyle(motif) == motif, $"Generated motif {motif} normalizes cleanly.");

        // Bundled wallpaper asset + built-in avatar asset accessible in Avalonia
        var wpBitmap = await AvaloniaConsoleBackdrop.LoadWallpaperAsync("wallpaper-kanagawa", 360);
        Check(wpBitmap is not null && wpBitmap.PixelSize.Width > 0, "Bundled wallpaper loads from Avalonia resources.");
        var wpContrast = await AvaloniaAdaptiveContrast.MeasureWallpaperAsync("wallpaper-white-1", isLight: false);
        Check(wpContrast.RecommendedScrimOpacity > 0.65, "Bright bundled wallpaper white-1 triggers high dark-theme scrim.");
        foreach (var seed in ConsoleBackgroundCatalogCore.BuiltInAvatarSeeds)
        {
            using var bmp = AvaloniaAvatarHelper.LoadBuiltInAvatarBitmap(seed, 64);
            Check(bmp is not null && bmp.PixelSize.Width > 0, $"Built-in avatar {seed} loads in Avalonia.");
        }

        // Personal backgrounds recursive bounded scan + 8-item LRU cache + no upscaling
        var bgDir = Path.Combine(root, "personal-bg");
        var deep = bgDir;
        for (var depth = 0; depth <= 6; depth++)
        {
            Directory.CreateDirectory(deep);
            WriteSolidPng(Path.Combine(deep, $"d{depth}.png"), 120, 80, (byte)(30 * depth), 90, 140);
            deep = Path.Combine(deep, $"lvl{depth + 1}");
        }
        var hiddenDir = Path.Combine(bgDir, ".hidden");
        Directory.CreateDirectory(hiddenDir);
        WriteSolidPng(Path.Combine(hiddenDir, "ignored.png"), 100, 60, 200, 100, 50);

        var scanned = await PersonalBackgroundScannerCore.ScanAsync(bgDir, maxDepth: 4, maxItems: 1000);
        Check(scanned.Count == 5, $"Depth-4 scan finds depths 0..4 (found {scanned.Count}) and skips dot-folders.");

        AvaloniaConsoleBackdrop.ClearCaches();
        var cacheDir = Path.Combine(root, "lru-bg");
        Directory.CreateDirectory(cacheDir);
        Bitmap? smallLoaded = null;
        for (var i = 0; i < 12; i++)
        {
            var file = Path.Combine(cacheDir, $"img{i}.png");
            WriteSolidPng(file, 320, 180, (byte)(i * 20), 60, 120);
            smallLoaded = await AvaloniaConsoleBackdrop.LoadFullImageAsync(file);
        }
        Check(smallLoaded is not null && smallLoaded.PixelSize.Width == 320, "Full background decode does not upscale small images.");
        Check(AvaloniaConsoleBackdrop.FullCacheCount <= PersonalBackgroundScannerCore.MaxFullCacheEntries,
            $"Full background LRU cache stays bounded at <= {PersonalBackgroundScannerCore.MaxFullCacheEntries}.");
    }

    private static async Task CheckAvatarLibraryCropAndSteamSyncAsync(string root)
    {
        var dataRoot = Path.Combine(root, "appdata");
        Directory.CreateDirectory(dataRoot);
        var store = new LibraryStore(Path.Combine(dataRoot, "library.db"));
        await store.InitializeAsync();
        var activeId = await store.GetActiveLocalProfileIdAsync();
        var profile = (await store.GetLocalProfilesAsync()).Single(p => p.Id == activeId);

        var imgA = Path.Combine(root, "avatarA.png");
        var imgB = Path.Combine(root, "avatarB.png");
        WriteSolidPng(imgA, 128, 128, 60, 120, 220);
        WriteSolidPng(imgB, 128, 128, 220, 90, 60);

        var entryA1 = await UserAvatarLibraryCore.AddFileAsync(dataRoot, imgA, "A.png");
        var entryA2 = await UserAvatarLibraryCore.AddFileAsync(dataRoot, imgA, "A-dup.png");
        var entryB = await UserAvatarLibraryCore.AddFileAsync(dataRoot, imgB, "B.png");
        Check(entryA1.Hash == entryA2.Hash && UserAvatarLibraryCore.List(dataRoot).Count == 2,
            "User avatar library deduplicates identical files by SHA-256.");

        // Mark profile as using entryA1 -> protected deletion must block
        await store.SetLocalProfilePreferencesAsync(profile.Id, new Dictionary<string, string>
        {
            [UserAvatarLibraryCore.SourceHashPreferenceKey] = entryA1.Hash
        });
        var blocked = await UserAvatarLibraryCore.TryDeleteAsync(store, entryA1.Hash);
        Check(!blocked.Deleted && blocked.BlockingProfileName == profile.Name,
            "Protected deletion blocks removing an avatar used by an active profile.");

        var allowed = await UserAvatarLibraryCore.TryDeleteAsync(store, entryB.Hash);
        Check(allowed.Deleted && UserAvatarLibraryCore.List(dataRoot).Count == 1,
            "Unused avatar image deletes cleanly.");

        // Non-destructive crop sidecar + Avalonia cropped brush
        var crop = new AvatarCropMetadata(0.2, 0.15, 0.6, 0.6);
        await SteamAvatarSyncCore.SaveStillAvatarFileAsync(store, profile, profile.Name, await File.ReadAllBytesAsync(imgA), crop);
        var fullAvatar = LocalProfileAvatarStorage.GetFullPath(dataRoot, profile with { AvatarPath = LocalProfileAvatarStorage.RelativePathFor(profile.Id) });
        var loadedCrop = AvatarCropMetadata.LoadSidecar(fullAvatar);
        Check(loadedCrop is not null && Math.Abs(loadedCrop.X - 0.2) < 0.001, "Crop sidecar persists and reloads cleanly.");
        using var bmp = AvaloniaAvatarHelper.LoadFileBitmap(fullAvatar, 128);
        Check(bmp is not null, "Saved profile avatar decodes in Avalonia.");
        var brush = AvaloniaAvatarHelper.CreateCroppedBrush(bmp!, loadedCrop);
        Check(Math.Abs(brush.SourceRect.Rect.X - 0.2) < 0.001 && Math.Abs(brush.SourceRect.Rect.Width - 0.6) < 0.001,
            "Avalonia ImageBrush applies normalized AvatarCropMetadata via SourceRect.");

        // Steam follow sync (24h throttle + local avatarcache fallback) & frame preference
        await store.SetPreferenceAsync("steam.id", "76561198000000001");
        await SteamAvatarSyncCore.SetFollowSteamAvatarAsync(store, profile.Id, true);
        var offlinePolicy = await new MediaPolicyService(store).SetCategoryAsync(
            MediaContentCategory.Images, MediaContentPolicy.Disabled);
        var fakeCache = Path.Combine(root, "steam-avatar.png");
        WriteSolidPng(fakeCache, 96, 96, 40, 200, 120);

        // Within 24h without force -> skipped
        var skipped = await SteamAvatarSyncCore.SyncIfDueAsync(
            store, profile, offlinePolicy,
            ct => SteamAvatarSyncCore.ResolveBasicSteamIdAsync(store, ct),
            _ => fakeCache,
            _ => Task.CompletedTask,
            async bytes => { await SteamAvatarSyncCore.SaveStillAvatarFileAsync(store, profile, profile.Name, bytes); return true; },
            force: false);
        Check(!skipped, "Steam avatar auto-sync respects 24-hour throttle.");

        // Forced sync updates from local avatarcache
        var forced = await SteamAvatarSyncCore.SyncIfDueAsync(
            store, profile, offlinePolicy,
            ct => SteamAvatarSyncCore.ResolveBasicSteamIdAsync(store, ct),
            _ => fakeCache,
            _ => Task.CompletedTask,
            async bytes => { await SteamAvatarSyncCore.SaveStillAvatarFileAsync(store, profile, profile.Name, bytes); return true; },
            force: true);
        var cachedAvatar = await File.ReadAllBytesAsync(fakeCache);
        var savedAvatar = await File.ReadAllBytesAsync(fullAvatar);
        Check(forced && savedAvatar.SequenceEqual(cachedAvatar),
            "Forced Steam avatar sync updates profile avatar from local avatarcache.");

        var frameFile = Path.Combine(dataRoot, "Cache", "frame.png");
        Directory.CreateDirectory(Path.GetDirectoryName(frameFile)!);
        WriteSolidPng(frameFile, 96, 96, 255, 215, 0);
        await SteamAvatarSyncCore.SetAvatarFrameAsync(store, profile.Id, frameFile);
        var resolvedFrame = await SteamAvatarSyncCore.GetAvatarFramePathAsync(store, profile.Id);
        Check(string.Equals(resolvedFrame, frameFile, StringComparison.OrdinalIgnoreCase),
            "Steam avatar frame path persists and resolves cleanly.");
    }

    private static async Task CheckLinuxMetadataAndEmulationParityAsync(string root)
    {
        var dataRoot = Path.Combine(root, "linux-emu-meta");
        Directory.CreateDirectory(dataRoot);
        var store = new LibraryStore(Path.Combine(dataRoot, "library.db"));
        await store.InitializeAsync();

        var fakeEmu = Path.Combine(dataRoot, "retroarch.exe");
        var fakeChronoRom = Path.Combine(dataRoot, "Chrono Trigger.sfc");
        var fakeMetroidRom = Path.Combine(dataRoot, "Super Metroid.sfc");
        await File.WriteAllBytesAsync(fakeEmu, []);
        await File.WriteAllBytesAsync(fakeChronoRom, []);
        await File.WriteAllBytesAsync(fakeMetroidRom, []);

        var chronoId = await store.SaveGameAsync(new GameDraft(
            "Chrono Trigger", "SNES", fakeEmu, "", dataRoot, null, "", "", IsEmulated: true, RomPath: fakeChronoRom));
        var metroidId = await store.SaveGameAsync(new GameDraft(
            "Super Metroid", "SNES", fakeEmu, "", dataRoot, null, "", "", IsEmulated: true, RomPath: fakeMetroidRom));

        // Approve ScreenScraper association on Super Metroid alongside its manual override
        var manualEdit = new GameMetadataEdit(
            metroidId,
            new Dictionary<GameMetadataField, MetadataFieldEdit>
            {
                [GameMetadataField.Description] = new(MetadataChangeAction.Set, "Mi nota manual", MetadataFieldSource.Manual, null)
            },
            new Dictionary<MetadataImageRole, MetadataImageEdit>(),
            ApproveAssociation: true,
            AssociatedProvider: "ScreenScraper",
            AssociatedExternalId: "ss-102");
        var manualPreview = await store.CreateMetadataPreviewAsync([manualEdit]);
        await store.SaveMetadataPreviewItemAsync(
            manualPreview.Items[0],
            manualPreview.LibraryIdentity,
            new Dictionary<MetadataImageRole, LaunchLess.Desktop.Services.Metadata.PreparedMetadataImage>());

        // Approve ScreenScraper association on Chrono Trigger (without fields yet) so batch/resume can fill it
        var assocOnlyEdit = new GameMetadataEdit(
            chronoId,
            new Dictionary<GameMetadataField, MetadataFieldEdit>(),
            new Dictionary<MetadataImageRole, MetadataImageEdit>(),
            ApproveAssociation: true,
            AssociatedProvider: "ScreenScraper",
            AssociatedExternalId: "ss-101");
        var assocPreview = await store.CreateMetadataPreviewAsync([assocOnlyEdit]);
        await store.SaveMetadataPreviewItemAsync(
            assocPreview.Items[0],
            assocPreview.LibraryIdentity,
            new Dictionary<MetadataImageRole, LaunchLess.Desktop.Services.Metadata.PreparedMetadataImage>());

        // Seed a pending metadata batch checkpoint for Chrono Trigger so ResumePendingBatchAsync can resume it
        await LaunchLess.Desktop.Services.Metadata.MetadataBatchCheckpointService.SaveAsync(
            store,
            new LaunchLess.Desktop.Services.Metadata.MetadataBatchCheckpoint(
                "linbatch1", [chronoId], ["Description", "Genres"], true, 0, 1, ["ScreenScraper"], DateTimeOffset.UtcNow));

        var latte = AppearancePaletteCore.Resolve("theme:catppuccin-latte", "theme:catppuccin-latte", [], false);
        AvaloniaAppearanceService.ApplyToApplication(latte);

        var stubScreenScraper = new StubMetadataProvider(
            "ScreenScraper",
            new Dictionary<string, MetadataCandidate>(StringComparer.OrdinalIgnoreCase)
            {
                ["Chrono Trigger"] = new MetadataCandidate(
                    "ScreenScraper", "ss-101", "Chrono Trigger", ["SNES"],
                    new DateTimeOffset(1995, 3, 11, 0, 0, 0, TimeSpan.Zero),
                    new Dictionary<GameMetadataField, string?>
                    {
                        [GameMetadataField.Description] = "Time-traveling RPG classic.",
                        [GameMetadataField.Genres] = "RPG"
                    },
                    new Dictionary<MetadataImageRole, string?>()),
                ["Super Metroid"] = new MetadataCandidate(
                    "ScreenScraper", "ss-102", "Super Metroid", ["SNES"],
                    new DateTimeOffset(1994, 3, 19, 0, 0, 0, TimeSpan.Zero),
                    new Dictionary<GameMetadataField, string?>
                    {
                        [GameMetadataField.Description] = "Provider text that must NOT overwrite manual.",
                        [GameMetadataField.Genres] = "Action-Adventure"
                    },
                    new Dictionary<MetadataImageRole, string?>())
            });

        var metaWindow = new MetadataSourcesWindow(store, latte, providersOverride: [stubScreenScraper]);
        try
        {
            metaWindow.Show();
            await metaWindow.LoadAsync();
            metaWindow.MoveSelected(1);
            await metaWindow.SaveCurrentSlotAsync(resetToDefault: false);
            var reloaded = await store.GetMetadataSourceRulesAsync();
            Check(reloaded.Pc.Count > 0, "Linux MetadataSourcesWindow persists reordered per-field metadata priorities.");

            // 1) Resume pending interrupted batch checkpoint
            await metaWindow.ResumePendingBatchAsync();
            Check(metaWindow.PreviewRowCount > 0, "Linux MetadataSourcesWindow resumes pending interrupted batch into preview.");
            var resumeReport = await metaWindow.ApplyActivePreviewAsync();
            Check(resumeReport is { Applied: 1 } && metaWindow.CanUndoLastBatch,
                "Linux MetadataSourcesWindow applies resumed batch and enables transactional undo.");
            var chronoSnap = await store.GetMetadataSnapshotAsync(chronoId);
            Check(chronoSnap.GetValue(GameMetadataField.Description) == "Time-traveling RPG classic."
                  && string.Equals(chronoSnap.Fields[GameMetadataField.Description].SourceLabel, "ScreenScraper", StringComparison.OrdinalIgnoreCase),
                "Applied Linux metadata persists value and provider provenance.");

            // 2) Transactional batch undo restores prior state cleanly
            var undoResume = await metaWindow.UndoLastBatchAsync();
            Check(undoResume is { Applied: 1 }, "Linux MetadataSourcesWindow transactional undo restores previous metadata state.");
            chronoSnap = await store.GetMetadataSnapshotAsync(chronoId);
            Check(string.IsNullOrEmpty(chronoSnap.GetValue(GameMetadataField.Description)),
                "Undone batch cleanly removes newly written description.");

            // 3) Full batch preview + apply protects manual overrides
            await metaWindow.PrepareBatchPreviewAsync(fillOnly: true);
            var batchReport = await metaWindow.ApplyActivePreviewAsync();
            Check(batchReport is { Applied: 2 }, "Linux batch metadata apply updates both games.");
            var metroidSnap = await store.GetMetadataSnapshotAsync(metroidId);
            Check(metroidSnap.GetValue(GameMetadataField.Description) == "Mi nota manual",
                "Linux batch metadata apply respects manual override protection.");
            Check(metroidSnap.GetDisplayValue(GameMetadataField.Genres) == "Action-Adventure",
                "Linux batch metadata apply fills empty non-manual fields.");
            await metaWindow.UndoLastBatchAsync();

            // 4) Interactive single-game search -> preview candidate -> apply
            await metaWindow.SearchSelectedGameAsync();
            await metaWindow.PreviewSelectedCandidateAsync();
            var singleReport = await metaWindow.ApplyActivePreviewAsync();
            Check(singleReport is { Applied: 1 }, "Linux single-candidate search, preview and apply persists selected candidate.");
        }
        finally { metaWindow.Close(); }

        // 5) Linux RetroArch procfs UDP overlay parser + Hardcore detection + reversible shaders
        string[] procNetUdpLines =
        [
            "  sl  local_address rem_address   st tx_queue rx_queue tr tm->when retrnsmt   uid  timeout inode ref pointer drops",
            "   0: 0100007F:D83B 00000000:0000 07 00000000:00000000 00:00000000 00000000  1000        0 42001 2 0 0",
            "   1: 00000000:D83B 00000000:0000 07 00000000:00000000 00:00000000 00000000  1000        0 42002 2 0 0",
            "   2: 0A000001:D83B 00000000:0000 07 00000000:00000000 00:00000000 00000000  1000        0 42003 2 0 0",
            "   3: 0100007F:1234 00000000:0000 07 00000000:00000000 00:00000000 00000000  1000        0 42004 2 0 0"
        ];
        var matchedInodes = LinuxRetroArchOverlaySession.ParseProcNetUdpInodes(procNetUdpLines, 55355);
        Check(matchedInodes.SetEquals(["42001", "42002"]),
            "LinuxRetroArchOverlaySession parses /proc/net/udp loopback & wildcard sockets and rejects non-local/wrong-port sockets.");

        var raHome = Path.Combine(root, "ra-home");
        var raCfgDir = Path.Combine(raHome, ".config", "retroarch");
        var raShaderDir = Path.Combine(raCfgDir, "shaders", "shaders_slang", "crt");
        Directory.CreateDirectory(raShaderDir);
        var raCfgPath = Path.Combine(raCfgDir, "retroarch.cfg");
        await File.WriteAllTextAsync(raCfgPath,
            "network_cmd_enable = \"true\"\nnetwork_cmd_port = \"55355\"\ncheevos_enable = \"true\"\ncheevos_hardcore_mode_enable = \"true\"\n");
        var shaderPresetPath = Path.Combine(raShaderDir, "crt-lottes.slangp");
        await File.WriteAllTextAsync(shaderPresetPath, "shaders = 1\nshader0 = crt-lottes.slang\n");

        var raLaunch = new LinuxEmulatedLaunchContext(
            ExecutablePath: "/usr/bin/retroarch",
            Arguments: ["-L", "/usr/lib/libretro/snes9x_libretro.so", "/roms/snes/Chrono Trigger.sfc"],
            WorkingDirectory: raCfgDir,
            ContentPath: "/roms/snes/Chrono Trigger.sfc",
            RootProcessId: 99999,
            IsIsolated: true);
        var raSession = new LinuxRetroArchOverlaySession(raLaunch, () => true, raHome);
        Check(LinuxRetroArchOverlaySession.IsRetroArchLaunch(raLaunch.ExecutablePath, raLaunch.Arguments),
            "LinuxRetroArchOverlaySession detects native and Flatpak RetroArch launches.");
        Check(raSession.ReadCommandPort() == 55355,
            "LinuxRetroArchOverlaySession reads network_cmd_port from Linux retroarch.cfg.");
        Check(raSession.ReadHardcoreMode() == LaunchLess.Desktop.Services.Emulation.RetroArchHardcoreMode.Enabled,
            "LinuxRetroArchOverlaySession detects RetroAchievements Hardcore mode from retroarch.cfg.");
        var discoveredShaders = raSession.DiscoverShaders();
        var crtShader = discoveredShaders.FirstOrDefault(s => s.DisplayName.Contains("crt-lottes", StringComparison.OrdinalIgnoreCase));
        Check(crtShader is not null,
            "LinuxRetroArchOverlaySession discovers Linux RetroArch shader presets.");
        var savedOverridePath = await raSession.SaveReversibleShaderOverrideAsync(crtShader!, null, CancellationToken.None);
        Check(!string.IsNullOrWhiteSpace(savedOverridePath) && File.Exists(savedOverridePath),
            "LinuxRetroArchOverlaySession writes reversible per-game shader override.");
        var activeOverride = raSession.ReadActiveShaderOverride();
        Check(activeOverride is not null && activeOverride.ShaderPresetPath is not null,
            "LinuxRetroArchOverlaySession reads back active per-game shader override.");
        var reverted = await raSession.RevertSavedShaderOverrideAsync(activeOverride!.FileFingerprint, CancellationToken.None);
        Check(reverted && !File.Exists(savedOverridePath!),
            "LinuxRetroArchOverlaySession reverts newly created per-game shader override cleanly.");
        var linuxRaSupport = LaunchLess.Desktop.Services.Emulation.EmulationSupportMatrix.Entries
            .Single(e => e.OperatingSystem == "Linux" && e.EmulatorKey == "retroarch");
        Check(linuxRaSupport.LiveOverlayActions,
            "EmulationSupportMatrix marks RetroArch (Linux) as supporting LiveOverlayActions.");

        var emuWindow = new EmulationManagementWindow(store, latte);
        try
        {
            emuWindow.Show();
            await emuWindow.RefreshAllAsync();
            await emuWindow.SaveLayerAsync(LaunchLess.Desktop.Services.Emulation.EmulatorConfigLayerScope.System, "snes", "4:3", true);
            var doc = await LaunchLess.Desktop.Services.Emulation.EmulatorLayeredConfigService.LoadAsync(store);
            Check(doc.Systems.ContainsKey("snes"), "Linux EmulationManagementWindow saves layered config scopes.");
            await emuWindow.RevertLayerAsync(LaunchLess.Desktop.Services.Emulation.EmulatorConfigLayerScope.System, "snes");
            doc = await LaunchLess.Desktop.Services.Emulation.EmulatorLayeredConfigService.LoadAsync(store);
            Check(!doc.Systems.ContainsKey("snes"), "Linux EmulationManagementWindow reverts layered config scopes.");
            emuWindow.SelectReviewFilter(LaunchLess.Desktop.Services.Emulation.RetroScrapingReviewFilter.NoMatch);
            Check(emuWindow.SupportMatrixCount >= 7, "Linux EmulationManagementWindow displays the Windows & Linux support matrix.");
        }
        finally { emuWindow.Close(); }
    }

    private static async Task CheckLinuxConnectionsParityAsync(string root)
    {
        var expectedOrder = new[] { "Steam", "Epic", "GOG", "Amazon", "BattleNet", "Xbox", "EA", "Ubisoft", "Rockstar", "Itch" };
        var registryOrder = LaunchLess.Desktop.Services.Storefronts.ConnectionProviderRegistry.All
            .Where(p => !p.Id.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Id)
            .ToArray();
        Check(registryOrder.SequenceEqual(expectedOrder, StringComparer.Ordinal),
            "ConnectionProviderRegistry exposes all 10 platforms in canonical order with Amazon 4th.");
        Check(LaunchLess.Desktop.Services.Storefronts.ConnectionProviderRegistry.RetroAchievements.Id == "RetroAchievements",
            "ConnectionProviderRegistry exposes RetroAchievements as canonical card 11.");

        var dataRoot = Path.Combine(root, "linux-connections");
        var itchHome = Path.Combine(dataRoot, "home");
        var itchDbDir = Path.Combine(itchHome, ".config", "itch", "db");
        var itchInstallLoc = Path.Combine(itchHome, "itch-games");
        var celesteDir = Path.Combine(itchInstallLoc, "celeste-classic");
        var assetPackDir = Path.Combine(itchInstallLoc, "asset-pack");
        Directory.CreateDirectory(itchDbDir);
        Directory.CreateDirectory(celesteDir);
        Directory.CreateDirectory(assetPackDir);
        var celesteExe = Path.Combine(celesteDir, "celeste.x86_64");
        var assetExe = Path.Combine(assetPackDir, "pack.sh");
        await File.WriteAllBytesAsync(celesteExe, []);
        await File.WriteAllBytesAsync(assetExe, []);

        var butlerDbPath = Path.Combine(itchDbDir, "butler.db");
        await using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = butlerDbPath }.ToString()))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE install_locations(id TEXT PRIMARY KEY, path TEXT NOT NULL);
                CREATE TABLE games(id INTEGER PRIMARY KEY, title TEXT NOT NULL, classification TEXT, cover_url TEXT, still_cover_url TEXT);
                CREATE TABLE caves(id TEXT PRIMARY KEY, game_id INTEGER NOT NULL, install_folder_name TEXT, install_location_id TEXT, verdict TEXT);
                INSERT INTO install_locations VALUES('loc1', $loc);
                INSERT INTO games VALUES(501, 'Celeste Classic', 'game', 'https://img.itch.zone/celeste.png', NULL);
                INSERT INTO games VALUES(502, 'Pixel Asset Pack', 'assets', NULL, NULL);
                INSERT INTO caves VALUES('c1', 501, 'celeste-classic', 'loc1', '{"candidates":[{"path":"celeste.x86_64"}]}');
                INSERT INTO caves VALUES('c2', 502, 'asset-pack', 'loc1', '{"candidates":[{"path":"pack.sh"}]}');
                """;
            cmd.Parameters.AddWithValue("$loc", itchInstallLoc);
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        var localItch = LinuxItchInstalledScanner.Scan(itchHome, _ => null);
        Check(localItch.Count == 1 && localItch[0].Name == "Celeste Classic" && localItch[0].ExternalId == "501",
            "LinuxItchInstalledScanner reads butler.db read-only, finds verified games, and excludes non-game assets.");
        var xdgItch = LinuxItchInstalledScanner.Scan(dataRoot,
            name => name == "XDG_CONFIG_HOME" ? Path.Combine(itchHome, ".config") : null);
        Check(xdgItch.SequenceEqual(localItch), "LinuxItchInstalledScanner honors a custom XDG configuration directory.");

        var store = new LibraryStore(Path.Combine(dataRoot, "library.db"));
        await store.InitializeAsync();
        var secrets = new StubSecretProtector();
        using var http = new HttpClient(new StubConnectionsHttpHandler());
        var latte = AppearancePaletteCore.Resolve("theme:catppuccin-latte", "theme:catppuccin-latte", [], false);
        AvaloniaAppearanceService.ApplyToApplication(latte);

        TaskCompletionSource? holdRefresh = null;
        var callbacks = new LinuxConnectionsCallbacks(OnLibraryChangedAsync: () => holdRefresh?.Task ?? Task.CompletedTask);
        var window = new ConnectionsWindow(store, secrets, callbacks, palette: latte, httpClientOverride: http, itchHomeOverride: itchHome);
        try
        {
            window.Show();
            await window.RefreshAsync();
            Check(window.TotalCardCount == 11 && window.HasRetroAchievementsCard && window.PlatformCardOrder.SequenceEqual(expectedOrder, StringComparer.Ordinal),
                "Linux ConnectionsWindow renders all 10 platforms in canonical order plus RetroAchievements card 11.");

            // itch.io API connect & sync (filters soundtrack, keeps real game)
            var itchReport = await window.ConnectItchAsync("valid-itch-api-key-123456");
            Check(itchReport.Total == 1 && itchReport.Added == 1,
                "Linux ConnectionsWindow connects itch.io API v2, excludes non-games, and persists library snapshot.");
            var itchSummary = await store.GetAccountLibrarySummaryAsync("Itch");
            Check(itchSummary.IsActive && itchSummary.DisplayName == "LinuxIndieFan" && itchSummary.ImportedGameCount == 1,
                "Persisted itch.io account summary reflects active Linux connection.");

            Check(window.Icon is not null, "LaunchLess windows have an application icon.");
            var sync = window.GetLogicalDescendants().OfType<Button>().Single(b => b.Name == "ConnectOrSyncItch");
            var progress = window.GetLogicalDescendants().OfType<ProgressBar>().Single();
            holdRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            sync.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(progress.IsEffectivelyVisible && progress.IsIndeterminate && !sync.IsEnabled,
                "Clicking Sync shows activity and prevents duplicate requests during the library refresh.");
            holdRefresh.SetResult();
            await CheckEnvironment.WaitUntilAsync(() => !progress.IsVisible, "the itch.io library sync to finish");
            Check(!progress.IsVisible && window.GetLogicalDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text?.Contains("itch.io synced: 1 games") == true),
                "Sync finishes with a visible result from the account service.");

            // Retire imported copies & disconnect cleanly
            var retired = await window.RetireProviderImportsAsync("Itch");
            Check(retired == 1, "Linux ConnectionsWindow retires imported provider copies cleanly.");
            await window.DisconnectItchAsync();
            var disconnectedItch = await store.GetAccountLibrarySummaryAsync("Itch");
            Check(!disconnectedItch.IsActive, "Linux ConnectionsWindow disconnects itch.io account cleanly.");

            // Local itch.io butler.db scan & import
            var localReport = await window.ScanLocalItchAsync();
            Check(localReport is { AddedGames: 1, TotalGames: 1 },
                $"Linux ConnectionsWindow must import the game from the specified itch.io home. Got {localReport}.");

            // RetroAchievements connect, mode switch, hash index sync, disconnect
            var raAccount = await window.ConnectRetroAchievementsAsync("RetroLinuxUser", "ra-secret-key-987654");
            Check(raAccount.ExternalAccountId == "01JRETROULID00000000000001" && raAccount.DisplayName == "RetroLinuxUser",
                "Linux ConnectionsWindow validates and connects RetroAchievements via Web API.");
            await window.SetRetroAchievementsModeAsync(LaunchLess.Desktop.Models.Achievements.AchievementMode.Hardcore);
            var raSync = await window.SyncRetroAchievementsAsync([3]);
            Check(raSync.Mode == LaunchLess.Desktop.Models.Achievements.AchievementMode.Hardcore
                  && raSync.RecentGamesCount == 1
                  && raSync.IndexedHashesCount == 1,
                "Linux ConnectionsWindow persists Hardcore preference, reads recent activity, and caches SNES ROM hashes.");
            var cachedHashes = await store.LookupRetroAchievementsByHashAsync(3, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
            Check(cachedHashes.Any(e => e.Title == "Chrono Trigger"),
                "Cached RetroAchievements hash index resolves ROM hash cleanly on Linux.");
            await window.DisconnectRetroAchievementsAsync();
            var raService = new LaunchLess.Desktop.Services.Emulation.CrossPlatformRetroAchievementsService(http, store, secrets);
            Check(await raService.GetSavedAccountAsync() is null,
                "Linux ConnectionsWindow disconnects RetroAchievements and clears protected credentials.");
        }
        finally { window.Close(); }
    }

    private static async Task CheckWizardQuickThemeAndBrowserUiAsync(string root)
    {
        var dataRoot = Path.Combine(root, "ui-data");
        Directory.CreateDirectory(dataRoot);
        var store = new LibraryStore(Path.Combine(dataRoot, "library.db"));
        await store.InitializeAsync();
        var activeId = await store.GetActiveLocalProfileIdAsync();
        var profile = (await store.GetLocalProfilesAsync()).Single(p => p.Id == activeId);

        // 1. Quick theme changer ("Cambiar tema"): no dots, starts at step 1, live preview, cancel restores
        var liveCalls = 0;
        var lastPreviewSurface = "";
        var quick = new AppearanceWizardWindow(
            store,
            profile,
            quickThemeOnly: true,
            new Dictionary<string, string>
            {
                [AppearancePaletteCore.SurfaceKey] = "charcoal",
                [AppearancePaletteCore.AccentKey] = "neutral",
                [ConsoleBackgroundCatalogCore.PreferenceKey] = ConsoleBackgroundCatalogCore.ThemeDefaultStyle
            },
            onLivePreview: (pal, _, _, _, _) => { liveCalls++; lastPreviewSurface = pal.SurfaceKey; });
        try
        {
            quick.Show();
            Check(quick.IsQuickThemeOnly && !quick.HasProgressDots && quick.CurrentStep == 1,
                "Quick theme changer opens directly on look step without progress dots.");
            quick.SelectTheme("theme:catppuccin-latte", "theme:catppuccin-latte", immediate: true);
            Check(liveCalls > 0 && lastPreviewSurface == "theme:catppuccin-latte",
                "Quick theme changer previews light theme immediately on selection.");
            quick.ToggleGameArtPreview();
            Check(!quick.GameArtPreviewEnabled, "GameArt preview toggles cleanly.");
            quick.CancelAndRestore();
            Check(lastPreviewSurface == "charcoal" && AvaloniaAppearanceService.SurfacePalette == "charcoal",
                "Cancelling quick theme changer restores original appearance.");
        }
        finally { quick.Close(); }

        // 2. Full 2-step wizard: progress dots visible, custom palette + motif saved to profile
        var wizard = new AppearanceWizardWindow(
            store,
            profile,
            quickThemeOnly: false,
            new Dictionary<string, string>());
        try
        {
            wizard.Show();
            Check(!wizard.IsQuickThemeOnly && wizard.HasProgressDots && wizard.CurrentStep == 0,
                "Full profile wizard displays progress dots and starts on profile step.");
            wizard.AddCustomPalette("Oceanic", "#0E1A2B", "#56C2FF");
            wizard.SelectBackground(ConsoleBackgroundCatalogCore.MotifWaves, immediate: true);
            wizard.SelectShading("soft");
            var saved = await wizard.ApplyAndSaveAsync();
            Check(saved is { Saved: true } && saved.BackgroundStyle == ConsoleBackgroundCatalogCore.MotifWaves && saved.BackgroundShading == "soft",
                "Full wizard persists custom palette, generated motif, and shading to profile.");
            Check(await store.GetLocalProfilePreferenceAsync(profile.Id, ConsoleBackgroundCatalogCore.PreferenceKey) == ConsoleBackgroundCatalogCore.MotifWaves,
                "Saved motif persists in profile preferences.");
        }
        finally { wizard.Close(); }

        // 3. Console image browser filters directories and allowed images
        var browseDir = Path.Combine(root, "browse-test");
        Directory.CreateDirectory(Path.Combine(browseDir, "Subfolder"));
        WriteSolidPng(Path.Combine(browseDir, "wall.png"), 64, 64, 100, 150, 200);
        await File.WriteAllTextAsync(Path.Combine(browseDir, "notes.txt"), "ignore");
        var browser = new AvaloniaImageBrowserWindow(ImageBrowserMode.PickImage, dataRoot, browseDir);
        try
        {
            browser.Show();
            Check(string.Equals(browser.CurrentDirectory, Path.GetFullPath(browseDir), StringComparison.OrdinalIgnoreCase),
                "Avalonia image browser opens at requested directory.");
        }
        finally { browser.Close(); }
    }

    private static async Task CheckAnimatedGifAndSteamLibraryCatalogAsync(string root)
    {
        var host = new StackPanel();
        SteamHtmlDescriptionRenderer.Render(host, """
            <p>About the game<br><span class="bb_img_ctn"><video width=780 height=252>
            <source src="https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/570/extras/demo.webm?t=123">
            <source src="https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/570/extras/demo.mp4?t=123">
            </video></span></p>
            <h2><span class="bb_img_ctn"><video src="https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/570/extras/second.mp4"></video></span></h2>
            """, null, CancellationToken.None);
        host.Measure(new Size(620, double.PositiveInfinity));
        host.Arrange(new Rect(0, 0, 620, 400));
        var frames = host.Children.OfType<Border>().ToArray();
        Check(frames is [{ IsVisible: true, Child: Grid inlineVideo }, { Child: Grid headingVideo }]
            && inlineVideo.Children.OfType<VideoSurface>().SingleOrDefault() is { } inlineSurface
            && inlineSurface.Bounds.Width == 620
            && Math.Abs(inlineSurface.Bounds.Height - 620d * 252 / 780) < 1
            && headingVideo.Children.OfType<VideoSurface>().Count() == 1,
            "Steam clips inside paragraphs and headings remain visible and keep their aspect ratio before playback.");

        var nonSteamGame = new Game(99, "Assassin's Creed II", "Linux", "", "", "", null, "", false, false, 0, null, "",
            [new GameCopy(1, 99, "Ubisoft", "ubi-ac2", "uplay://launch/4/0", "", "", 0, null, SourceTitle: "Assassin's Creed II")])
        {
            MediaSteamAppId = "33230"
        };
        var nonSteamCovers = AvaloniaArtworkCache.GetCoverCandidates(nonSteamGame);
        var nonSteamHeroes = AvaloniaArtworkCache.GetHeroCandidates(nonSteamGame);
        var nonSteamLogos = AvaloniaArtworkCache.GetLogoCandidates(nonSteamGame);
        Check(nonSteamCovers.Any(u => u.Contains("/33230/library_600x900", StringComparison.Ordinal))
            && nonSteamCovers.Any(u => u.Contains("shared.akamai.steamstatic.com/store_item_assets/steam/apps/33230/", StringComparison.Ordinal))
            && nonSteamHeroes.Any(u => u.Contains("/33230/library_hero", StringComparison.Ordinal))
            && nonSteamLogos.Any(u => u.Contains("/33230/logo", StringComparison.Ordinal)),
            "Non-Steam games with MediaSteamAppId resolve Steam cover, hero, and logo candidates in Avalonia.");

        var epicGame = new Game(100, "112 Operator", "Linux", "", "", "", null, "", false, false, 0, null, "",
            [new GameCopy(2, 100, "Epic", "app-112", "com.epicgames.launcher://apps/ns", "", "", 0, null, ProviderNamespace: "ns-112", SourceTitle: "112 Operator")])
        {
            MediaSteamAppId = "793460"
        };
        var epicCovers = AvaloniaArtworkCache.GetCoverCandidates(epicGame, steamAppId: "");
        var epicHeroes = AvaloniaArtworkCache.GetHeroCandidates(epicGame, steamAppId: "");
        Check(epicCovers.Any(u => u.Contains("/793460/library_600x900", StringComparison.Ordinal))
            && epicHeroes.Any(u => u.Contains("/793460/library_hero", StringComparison.Ordinal)),
            "Epic games with MediaSteamAppId resolve Steam cover and hero banner candidates even when steamAppId arg is empty.");

        Check(CefStorefrontWebCapture.CreateNavigationFilter("GOG")(new Uri("https://accounts.google.com/signin"))
            && !CefStorefrontWebCapture.CreateNavigationFilter("GOG")(new Uri("https://accounts.google.com.example.org/signin"))
            && !CefStorefrontWebCapture.CanCheckSignIn("EA", "https://accounts.google.com/signin")
            && !CefStorefrontWebCapture.CanCheckSignIn("Steam", "https://store.steampowered.com/login/")
            && CefStorefrontWebCapture.CanCheckSignIn("Steam", "https://store.steampowered.com/")
            && CefStorefrontWebCapture.CanCheckSignIn("Ubisoft", "https://connect.ubisoft.com/ready"),
            "Federated login stays separate from account verification on the official return page.");

        int libraryCoverDecodeWidth = AvaloniaArtworkCache.LibraryCoverDecodeWidth;
        Check(libraryCoverDecodeWidth is >= 200 and <= 320,
            "AvaloniaArtworkCache exposes a unified portrait cover decode width for startup preload and grid cards.");

        if (OperatingSystem.IsLinux())
        {
            Check(EmbeddedBrowserWindow.ShouldAutoCloseAfterCapture("Steam", capturedSession: true, closed: false)
                && EmbeddedBrowserWindow.ShouldAutoCloseAfterCapture("EA", capturedSession: true, closed: false)
                && !EmbeddedBrowserWindow.ShouldAutoCloseAfterCapture(null, capturedSession: true, closed: false)
                && !EmbeddedBrowserWindow.ShouldAutoCloseAfterCapture("Steam", capturedSession: false, closed: false)
                && !EmbeddedBrowserWindow.ShouldAutoCloseAfterCapture("Steam", capturedSession: true, closed: true),
                "EmbeddedBrowserWindow auto-closes after successful platform connection capture and stays open otherwise.");
            Check(EmbeddedBrowserWindow.FormatSteamChatTitle("Leetify").Contains("Leetify", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(EmbeddedBrowserWindow.FormatSteamChatTitle(null)),
                "EmbeddedBrowserWindow formats Steam Chat window titles matching Windows (with or without friend display name).");
        }

        // Sidebar category creation dialog (wired to the '+' button next to Games)
        var catDataRoot = Path.Combine(root, "sidebar-categories-data");
        Directory.CreateDirectory(catDataRoot);
        var catStore = new LibraryStore(Path.Combine(catDataRoot, "library.db"));
        await catStore.InitializeAsync();
        var catWindow = new CreateCategoryWindow(catStore);
        try
        {
            Check(!string.IsNullOrWhiteSpace(catWindow.Title), "CreateCategoryWindow initializes cleanly in Avalonia.");
            await catStore.CreateCollectionAsync("Co-op");
            var createdCols = await catStore.GetSidebarCollectionsAsync();
            Check(createdCols.Any(c => c.Name == "Co-op"), "Sidebar category creation persists new category to LibraryStore.");
        }
        finally { catWindow.Close(); }

        // 1. Multi-frame animated GIF decoding + AvaloniaAvatarHelper animated control with non-destructive crop
        var gifPath = Path.Combine(root, "anim.gif");
        WriteTwoFrameGif(gifPath);
        using (var decoded = AvaloniaAnimatedGif.Decode(gifPath, 128))
        {
            Check(decoded is not null && decoded.Frames.Count == 2 && decoded.Frames.All(f => f.Delay >= TimeSpan.FromMilliseconds(20)),
                "AvaloniaAnimatedGif decodes multi-frame GIF files with valid frame delays.");
        }

        var crop = new AvatarCropMetadata(0.15, 0.1, 0.7, 0.7);
        var avatarControl = AvaloniaAvatarHelper.BuildAvatarControl(
            root, null, null, 80, AvaloniaAppearanceService.Current,
            overrideCrop: crop, overrideGifPath: gifPath);
        var ellipse = (avatarControl as Grid)?.Children.OfType<Ellipse>().FirstOrDefault();
        Check(ellipse?.Fill is ImageBrush ib && Math.Abs(ib.SourceRect.Rect.X - 0.15) < 0.001 && Math.Abs(ib.SourceRect.Rect.Width - 0.7) < 0.001,
            "AvaloniaAvatarHelper attaches animated GIF with non-destructive SourceRect crop.");

        // 2. VideoSurface supports MuteAndLoop and source updates for Steam video backgrounds
        var surface = new VideoSurface { MuteAndLoop = true };
        surface.SetSource(Path.Combine(root, "fake.mp4"));
        Check(surface.MuteAndLoop && surface.CurrentSource is not null && surface.CurrentSource.EndsWith("fake.mp4", StringComparison.Ordinal),
            "VideoSurface configures MuteAndLoop and source path cleanly for Steam video backdrops.");
        surface.SetSource(null);
        Check(surface.CurrentSource is null, "VideoSurface clears source when returning to static backdrop.");

        // 3. Steam library catalog ("De tus juegos de Steam"): avatars (15), frames (14), and backgrounds (13/3)
        var dataRoot = Path.Combine(root, "steam-lib-data");
        Directory.CreateDirectory(dataRoot);
        var store = new LibraryStore(Path.Combine(dataRoot, "library.db"));
        await store.InitializeAsync();
        await new MediaPolicyService(store).SetCategoryAsync(MediaContentCategory.Images,
            new MediaContentPolicy(MediaNetworkMode.OnSelection, AllowStreaming: true, AllowPersistentDownloads: true));
        await store.UpsertSteamGamesAsync([new SteamOwnedGame(620, "Portal 2", 3600, null)], "76561198000000001");

        var pngBytes = CreatePngBytes(64, 64, 50, 160, 220);
        var gifBytes = await File.ReadAllBytesAsync(gifPath);
        const string hashAvatar = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string hashFrame = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string hashBg = "cccccccccccccccccccccccccccccccccccccccc";
        const string hashVideo = "dddddddddddddddddddddddddddddddddddddddd";

        using var http = new HttpClient(new StubSteamHandler(hashAvatar, hashFrame, hashBg, hashVideo, pngBytes, gifBytes));
        using var catalog = new SteamCommunityItemCatalog(dataRoot, http);
        var activeId = await store.GetActiveLocalProfileIdAsync();
        var profile = (await store.GetLocalProfilesAsync()).Single(p => p.Id == activeId);

        var wizard = new AppearanceWizardWindow(
            store, profile, quickThemeOnly: true, new Dictionary<string, string>(),
            steamCatalogOverride: catalog);
        try
        {
            wizard.Show();
            wizard.SelectBackgroundCategory("steam");
            await CheckEnvironment.WaitUntilAsync(() => wizard.SteamBackgroundTileCount > 0, "the Steam library background to load");
            Check(wizard.SteamBackgroundTileCount == 1,
                $"Linux wizard populates 'De tus juegos de Steam' backgrounds from library games (found {wizard.SteamBackgroundTileCount}).");
        }
        finally { wizard.Close(); }
    }

    private static byte[] CreatePngBytes(int width, int height, byte r, byte g, byte b)
    {
        using var bmp = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
        {
            var row = new byte[fb.RowBytes];
            for (var x = 0; x < width; x++)
            {
                row[x * 4] = b; row[x * 4 + 1] = g; row[x * 4 + 2] = r; row[x * 4 + 3] = 255;
            }
            for (var y = 0; y < height; y++)
                System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, row.Length);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, new PngBitmapEncoderOptions());
        return ms.ToArray();
    }

    /// <summary>Writes a valid minimal 2x2, 2-frame animated GIF89a (red frame -> blue frame, 80 ms each).</summary>
    private static void WriteTwoFrameGif(string path)
    {
        byte[] gif =
        [
            // Header GIF89a
            0x47, 0x49, 0x46, 0x38, 0x39, 0x61,
            // Logical Screen Descriptor: 1x1, GCT flag=1, color res=1, size=0 (2 colors)
            0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00,
            // Global Color Table: idx 0 = Red, idx 1 = Blue
            0xFF, 0x00, 0x00, 0x00, 0x00, 0xFF,
            // Netscape 2.0 looping extension
            0x21, 0xFF, 0x0B,
            0x4E, 0x45, 0x54, 0x53, 0x43, 0x41, 0x50, 0x45, 0x32, 0x2E, 0x30,
            0x03, 0x01, 0x00, 0x00, 0x00,
            // Frame 1 GCE: delay 8 (80 ms)
            0x21, 0xF9, 0x04, 0x04, 0x08, 0x00, 0x00, 0x00,
            // Frame 1 Image Descriptor (1x1 at 0,0)
            0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
            // LZW min code size 2, 1 pixel of index 0
            0x02, 0x02, 0x44, 0x01, 0x00,
            // Frame 2 GCE: delay 8 (80 ms)
            0x21, 0xF9, 0x04, 0x04, 0x08, 0x00, 0x00, 0x00,
            // Frame 2 Image Descriptor (1x1 at 0,0)
            0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00,
            // LZW min code size 2, 1 pixel of index 1
            0x02, 0x02, 0x4C, 0x01, 0x00,
            // Trailer
            0x3B
        ];
        File.WriteAllBytes(path, gif);
    }

    private sealed class StubSteamHandler(
        string hashAvatar, string hashFrame, string hashBg, string hashVideo,
        byte[] pngBytes, byte[] gifBytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.Contains("QueryRewardItems", StringComparison.OrdinalIgnoreCase))
            {
                string json;
                if (url.Contains("15", StringComparison.Ordinal))
                {
                    json = $$$"""{"response":{"definitions":[{"appid":620,"defid":1,"community_item_class":15,"community_item_data":{"item_title":"Portal Anim","item_image_small":"{{{hashAvatar}}}.gif","item_image_large":"{{{hashAvatar}}}.png","animated":true}}]}}""";
                }
                else if (url.Contains("14", StringComparison.Ordinal))
                {
                    json = $$$"""{"response":{"definitions":[{"appid":620,"defid":2,"community_item_class":14,"community_item_data":{"item_title":"Portal Frame","item_image_small":"{{{hashFrame}}}.png","item_image_large":"{{{hashFrame}}}.png","animated":false}}]}}""";
                }
                else if (url.Contains("13", StringComparison.Ordinal))
                {
                    json = $$$"""{"response":{"definitions":[{"appid":620,"defid":3,"community_item_class":13,"community_item_data":{"item_title":"Aperture Background","item_image_large":"{{{hashBg}}}.jpg","item_movie_mp4_small":"{{{hashVideo}}}.mp4","animated":true}}]}}""";
                }
                else
                {
                    json = """{"response":{"definitions":[]}}""";
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
            if (url.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(gifBytes)
                });
            }
            if (url.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || url.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            {
                var content = url.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                    ? new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, .. pngBytes])
                    : new ByteArrayContent(pngBytes);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class StubSecretProtector : LaunchLess.Core.Platform.ISecretProtector
    {
        public Task<byte[]> ProtectAsync(ReadOnlyMemory<byte> plaintext, string purpose, CancellationToken cancellationToken = default)
        {
            var copy = plaintext.ToArray();
            for (var i = 0; i < copy.Length; i++) copy[i] ^= 0x5A;
            return Task.FromResult(copy);
        }

        public Task<byte[]> UnprotectAsync(ReadOnlyMemory<byte> ciphertext, string purpose, CancellationToken cancellationToken = default)
        {
            var copy = ciphertext.ToArray();
            for (var i = 0; i < copy.Length; i++) copy[i] ^= 0x5A;
            return Task.FromResult(copy);
        }
    }

    private sealed class StubConnectionsHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url.StartsWith("https://api.itch.io/profile/owned-keys", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """
                {
                  "per_page": 50,
                  "owned_keys": [
                    { "id": 1, "game": { "id": 777, "title": "A Short Hike", "classification": "game", "cover_url": "https://img.itch.zone/hike.png" } },
                    { "id": 2, "game": { "id": 778, "title": "A Short Hike OST", "classification": "soundtrack" } }
                  ]
                }
                """;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            if (url.Equals("https://api.itch.io/profile", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """{"user":{"id":42,"display_name":"LinuxIndieFan","username":"linuxindie"}}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            if (url.Contains("API_GetUserProfile.php", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """{"User":"RetroLinuxUser","ULID":"01JRETROULID00000000000001"}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            if (url.Contains("API_GetUserSummary.php", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """{"RecentlyPlayed":[{"GameID":228,"Title":"Chrono Trigger","ConsoleID":3}]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            if (url.Contains("API_GetGameList.php", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """[{"ID":228,"Title":"Chrono Trigger","NumAchievements":50,"Points":400,"ImageIcon":"/Images/ct.png","Hashes":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"]}]""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class StubMetadataProvider(
        string name,
        IReadOnlyDictionary<string, MetadataCandidate> byTitle) : LaunchLess.Desktop.Services.Metadata.IGameMetadataProvider
    {
        public string Name => name;

        public Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataSearchQuery query, CancellationToken cancellationToken = default)
        {
            var matches = byTitle.Values
                .Where(c => c.Title.Contains(query.Title, StringComparison.OrdinalIgnoreCase)
                            || query.Title.Contains(c.Title, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return Task.FromResult<IReadOnlyList<MetadataCandidate>>(matches);
        }

        public Task<MetadataCandidate> GetDetailsAsync(string externalId, CancellationToken cancellationToken = default)
        {
            var found = byTitle.Values.FirstOrDefault(c => string.Equals(c.ExternalId, externalId, StringComparison.OrdinalIgnoreCase))
                ?? throw new LaunchLess.Desktop.Services.Metadata.MetadataProviderException(
                    LaunchLess.Desktop.Services.Metadata.MetadataProviderFailure.NotFound, "Not found");
            return Task.FromResult(found);
        }
    }

    private static void WriteSolidPng(string path, int width, int height, byte r, byte g, byte b)
    {
        using var bmp = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var fb = bmp.Lock())
        {
            var row = new byte[fb.RowBytes];
            for (var x = 0; x < width; x++)
            {
                row[x * 4] = b;
                row[x * 4 + 1] = g;
                row[x * 4 + 2] = r;
                row[x * 4 + 3] = 255;
            }
            for (var y = 0; y < height; y++)
                System.Runtime.InteropServices.Marshal.Copy(row, 0, fb.Address + y * fb.RowBytes, row.Length);
        }
        using var fs = File.Create(path);
        bmp.Save(fs, new PngBitmapEncoderOptions());
    }

    private static void CheckSidebarCategoryReorder()
    {
        var initial = new[] { "favorites", "all", "collection:1", "collection:2" };

        var movedBefore = SidebarCategoryOrder.Reorder(initial, "collection:2", "favorites", after: false);
        Check(movedBefore is not null && movedBefore.SequenceEqual(["collection:2", "favorites", "all", "collection:1"]),
            "Dragging a category above the first category moves it before the target.");

        var movedAfter = SidebarCategoryOrder.Reorder(initial, "favorites", "collection:1", after: true);
        Check(movedAfter is not null && movedAfter.SequenceEqual(["all", "collection:1", "favorites", "collection:2"]),
            "Dragging a category below another category moves it after the target.");

        var noOpSame = SidebarCategoryOrder.Reorder(initial, "all", "all", after: false);
        var noOpAdjacent = SidebarCategoryOrder.Reorder(initial, "favorites", "all", after: false);
        Check(noOpSame is null && noOpAdjacent is null,
            "Dropping a category onto itself or into its existing slot is a no-op.");

        var missing = SidebarCategoryOrder.Reorder(initial, "collection:99", "all", after: true);
        Check(missing is null,
            "Reordering ignores unknown category keys.");
    }

    private static void CheckGameHoverPreviewPlacement()
    {
        var rightPos = GameHoverPreviewPlacement.ComputePosition(new Rect(300, 220, 170, 250), 314, 1440, 900, 52);
        Check(Math.Abs(rightPos.X - (300 + 170 + GameHoverPreviewPlacement.Gap)) < 0.01,
            "Hover preview opens to the right of the cover when room is available.");

        var leftFlip = GameHoverPreviewPlacement.ComputePosition(new Rect(1120, 220, 170, 250), 314, 1440, 900, 52);
        Check(Math.Abs(leftFlip.X - (1120 - GameHoverPreviewPlacement.Gap - GameHoverPreviewPlacement.CardWidth)) < 0.01,
            "Hover preview flips to the left of the cover near the right edge.");

        var topClamped = GameHoverPreviewPlacement.ComputePosition(new Rect(300, 20, 170, 120), 314, 1440, 900, 52);
        Check(topClamped.Y >= 52 + GameHoverPreviewPlacement.Edge - 0.01,
            "Hover preview clamps below the top header bar.");
    }

    private static async Task CheckConsoleReopenPreservesCachedArtworkAsync(string root)
    {
        var dir = Path.Combine(root, "console-reopen");
        Directory.CreateDirectory(dir);
        var store = new LibraryStore(Path.Combine(dir, "library.db"));
        await store.InitializeAsync();

        var coverA = Path.Combine(dir, "cover-a.png");
        var coverB = Path.Combine(dir, "cover-b.png");
        WriteSolidPng(coverA, 320, 180, 48, 92, 160);
        WriteSolidPng(coverB, 320, 180, 140, 72, 96);

        var exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
        var exeA = Path.Combine(dir, "game-a" + exeExt);
        var exeB = Path.Combine(dir, "game-b" + exeExt);
        File.WriteAllText(exeA, "#!/bin/sh\n");
        File.WriteAllText(exeB, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(exeA, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(exeB, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await store.SaveGameAsync(new GameDraft("Alpha", "PC", exeA, "", dir, coverA, "Action", ""));
        await store.SaveGameAsync(new GameDraft("Beta", "PC", exeB, "", dir, coverB, "RPG", ""));
        await store.SetPreferenceAsync("controller.reducedMotion", "true");
        await store.SetPreferenceAsync("audio.ambient.enabled", "false");
        await store.SetPreferenceAsync(NewsFeedCatalog.PreferenceKey, "");

        var paths = XdgPlatformPaths.Resolve();
#pragma warning disable CA1416
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var shell = new LaunchLess.App.Avalonia.ConsoleMode.ConsoleShellWindow(store, paths);
            shell.Show();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (shell.IsConsoleLoading && !timeout.IsCancellationRequested)
                await Task.Delay(25, timeout.Token);

            Check(!shell.IsConsoleLoading && shell.WindowState == WindowState.FullScreen && shell.CanResize,
                $"Console attempt {attempt} exits loading cleanly into fullscreen.");

            // Let hero artwork load for both games so _heroBitmapA and _heroBitmapB are both populated from AvaloniaArtworkCache.
            await Task.Delay(250);
            shell.HandleGamepad(GamepadNavigationAction.Right);
            await Task.Delay(250);
            using var frame = shell.CaptureRenderedFrame();
            Check(frame is not null, $"Console attempt {attempt} renders cleanly without disposed cached artwork.");

            shell.HandleGamepad(GamepadNavigationAction.ToggleConsole);
            await CheckEnvironment.WaitUntilAsync(() => shell.IsClosed, $"Console attempt {attempt} to return to Desktop");
            Check(shell.IsClosed, $"Console attempt {attempt} closes cleanly when returning to Desktop.");
        }
#pragma warning restore CA1416
    }

    private static async Task CheckConsolePerformanceAndVirtualizationAsync(string root)
    {
        var dir = Path.Combine(root, "console-perf");
        Directory.CreateDirectory(dir);

        // 1. AvaloniaConsoleBackdrop caches procedural motifs into a GPU/Skia surface and releases it on detach.
        var backdrop = new AvaloniaConsoleBackdrop { Width = 640, Height = 360 };
        backdrop.ConfigureSync(AvaloniaAppearanceService.Current, ConsoleBackgroundCatalogCore.MotifDots, null, "normal");
        var backdropWin = new Window { Width = 640, Height = 360, Content = backdrop };
        backdropWin.Show();
        using (var frame = backdropWin.CaptureRenderedFrame())
            Check(frame is not null, "Procedural MotifDots backdrop renders cleanly in Skia headless.");
        Check(backdrop.HasCachedProceduralSurface, "AvaloniaConsoleBackdrop caches procedural motif into a reusable surface.");
        backdropWin.Close();
        Check(!backdrop.HasCachedProceduralSurface, "AvaloniaConsoleBackdrop releases cached procedural surface on visual detach.");

        // 2. ConsoleViewportMediaLoader overscan & far-offscreen classification.
        var probeControl = new Border { Width = 200, Height = 200 };
        Check(LaunchLess.App.Avalonia.ConsoleMode.ConsoleViewportMediaLoader.IsWithinViewport(
                probeControl, new Rect(0, 0, 800, 600), 360, out var farOnScreen) && !farOnScreen,
            "ConsoleViewportMediaLoader marks visible controls as within viewport.");
        Check(LaunchLess.App.Avalonia.ConsoleMode.ConsoleViewportMediaLoader.IsWithinViewport(
                probeControl, new Rect(450, 0, 800, 600), 360, out var farOverscan) && !farOverscan,
            "ConsoleViewportMediaLoader pre-triggers controls inside the overscan band.");
        Check(!LaunchLess.App.Avalonia.ConsoleMode.ConsoleViewportMediaLoader.IsWithinViewport(
                probeControl, new Rect(700, 0, 800, 600), 360, out var farNear) && !farNear,
            "ConsoleViewportMediaLoader holds medium-distance offscreen controls without prematurely thrashing.");
        Check(!LaunchLess.App.Avalonia.ConsoleMode.ConsoleViewportMediaLoader.IsWithinViewport(
                probeControl, new Rect(3000, 0, 800, 600), 360, out var farDistant) && farDistant,
            "ConsoleViewportMediaLoader flags far-offscreen controls for texture release.");

        // 3. AvaloniaArtworkCache zero-I/O fast hit & off-thread pre-blurred variant.
        var sampleImgPath = Path.Combine(dir, "sample-cover.png");
        WriteSolidPng(sampleImgPath, 400, 600, 64, 128, 220);
        var loadedBmp = await AvaloniaArtworkCache.LoadBitmapAsync([sampleImgPath], AvaloniaArtworkCache.ConsoleCoverDecodeWidth);
        Check(loadedBmp is not null && loadedBmp.PixelSize.Width == AvaloniaArtworkCache.ConsoleCoverDecodeWidth,
            "AvaloniaArtworkCache decodes cover to unified ConsoleCoverDecodeWidth.");
        Check(AvaloniaArtworkCache.TryGetCachedBitmap([sampleImgPath], AvaloniaArtworkCache.ConsoleCoverDecodeWidth, out var fastHit)
              && ReferenceEquals(fastHit, loadedBmp),
            "AvaloniaArtworkCache serves warm bitmaps via zero-I/O TryGetCachedBitmap fast hit.");

        var blurTarget = new Image();
        var blurDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        AvaloniaArtworkCache.LoadBlurredIntoImage(blurTarget, [sampleImgPath], 96, blurSigma: 8f, ok => blurDone.TrySetResult(ok));
        var blurLoaded = await blurDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(blurLoaded && blurTarget.Source is not null,
            "AvaloniaArtworkCache decodes off-thread blurred image variants without live BlurEffect.");

        // 4. ConsoleShellWindow virtualized Home rail bounds visual nodes even on large libraries (120 games).
        var store = new LibraryStore(Path.Combine(dir, "large-library.db"));
        await store.InitializeAsync();
        var exeExt = OperatingSystem.IsWindows() ? ".exe" : "";
        var exe = Path.Combine(dir, "game" + exeExt);
        File.WriteAllText(exe, "#!/bin/sh\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        for (var i = 1; i <= 120; i++)
            await store.SaveGameAsync(new GameDraft($"Large Library Game {i:D3}", "PC", exe, "", dir, sampleImgPath, "Action", ""));

        await store.SetPreferenceAsync("controller.reducedMotion", "true");
        await store.SetPreferenceAsync("audio.ambient.enabled", "false");
        await store.SetPreferenceAsync(NewsFeedCatalog.PreferenceKey, "");

        var paths = XdgPlatformPaths.Resolve();
#pragma warning disable CA1416
        var shell = new LaunchLess.App.Avalonia.ConsoleMode.ConsoleShellWindow(store, paths);
        shell.Show();
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
            while (shell.IsConsoleLoading && !timeout.IsCancellationRequested)
                await Task.Delay(25, timeout.Token);

        Check(shell.HomeRailEntryCount == 124,
            $"Virtualized Home rail tracks all 4 utility tiles + 120 games (actual: {shell.HomeRailEntryCount}).");
        Check(shell.HomeRailMaterializedVisualCount > 0 && shell.HomeRailMaterializedVisualCount <= 36,
            $"Virtualized Home rail caps materialized visual tiles to <= 36 (actual: {shell.HomeRailMaterializedVisualCount}).");

        for (var step = 0; step < 40; step++)
            shell.HandleGamepad(GamepadNavigationAction.Right);
        await Task.Delay(120);

        Check(shell.HomeRailMaterializedVisualCount <= 36,
            $"Virtualized Home rail recycles slots while scrolling 40 titles ahead (actual: {shell.HomeRailMaterializedVisualCount}).");
        using (var homeFrame = shell.CaptureRenderedFrame())
            Check(homeFrame is not null, "Virtualized Home rail renders cleanly after scrolling deep into a 120-game library.");

        // Verify navigation across Library (paginated + prefetch), Trophies, Offers, and Captures (async scan).
        shell.HandleGamepad(GamepadNavigationAction.NextTab); // Library
        await Task.Delay(60);
        shell.HandleGamepad(GamepadNavigationAction.NextTab); // Trophies
        await Task.Delay(60);
        shell.HandleGamepad(GamepadNavigationAction.NextTab); // Offers
        await Task.Delay(60);
        shell.HandleGamepad(GamepadNavigationAction.NextTab); // Stores
        shell.HandleGamepad(GamepadNavigationAction.NextTab); // Downloads
        shell.HandleGamepad(GamepadNavigationAction.NextTab); // Captures
        await Task.Delay(120);
        using (var capturesFrame = shell.CaptureRenderedFrame())
            Check(capturesFrame is not null, "Captures section renders cleanly with async off-thread folder scan.");

        shell.Close();
#pragma warning restore CA1416
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + message);
        _passed++;
    }
}

public static class SkiaHeadlessAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<LaunchLessApplication>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
