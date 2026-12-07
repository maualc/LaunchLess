using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using LaunchLess.App.Avalonia;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using Microsoft.Data.Sqlite;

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
            await using var session = HeadlessUnitTestSession.StartNew(typeof(SkiaHeadlessAppBuilder));
            await session.Dispatch(async () =>
            {
                await CheckThemesAndPalettesAsync(root.FullName);
                await CheckAdaptiveContrastAsync(root.FullName);
                await CheckBackdropsAndPersonalBackgroundsAsync(root.FullName);
                await CheckAvatarLibraryCropAndSteamSyncAsync(root.FullName);
                await CheckWizardQuickThemeAndBrowserUiAsync(root.FullName);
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
        await store.SetPreferenceAsync("media.images.networkMode", "off");
        var offlinePolicy = await new MediaPolicyService(store).LoadAsync();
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
        Check(forced, "Forced Steam avatar sync updates profile avatar from local avatarcache.");

        var frameFile = Path.Combine(dataRoot, "Cache", "frame.png");
        Directory.CreateDirectory(Path.GetDirectoryName(frameFile)!);
        WriteSolidPng(frameFile, 96, 96, 255, 215, 0);
        await SteamAvatarSyncCore.SetAvatarFrameAsync(store, profile.Id, frameFile);
        var resolvedFrame = await SteamAvatarSyncCore.GetAvatarFramePathAsync(store, profile.Id);
        Check(string.Equals(resolvedFrame, frameFile, StringComparison.OrdinalIgnoreCase),
            "Steam avatar frame path persists and resolves cleanly.");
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
            onLivePreview: (pal, _, _, _) => { liveCalls++; lastPreviewSurface = pal.SurfaceKey; });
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
