using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LaunchLess.Desktop;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Presentation;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Media;
using LaunchLess.Desktop.Services.Offers;
using LaunchLess.Desktop.ViewModels;

internal static partial class Program
{
    private static Task RunAppearanceThemesChecksAsync()
    {
        var all = AppearanceThemeCatalog.All;
        Check(all.Count >= 22, "El catálogo incluye los 18 temas oscuros y los 4 temas claros");
        Check(AppearanceThemeCatalog.Dark.Count >= 18, "Existen al menos 18 temas oscuros en el catálogo");
        Check(AppearanceThemeCatalog.Light.Count >= 4, "Existen al menos 4 temas claros en el catálogo");

        foreach (var id in new[] { "catppuccin-latte", "flexoki-light", "rose-pine-dawn", "white" })
        {
            var theme = AppearanceThemeCatalog.Find("theme:" + id);
            Check(theme is { IsLight: true }, $"El tema claro '{id}' existe y está marcado como claro");
        }

        // Verify legacy theme:<id> keys still resolve cleanly.
        foreach (var legacyId in new[] { "catppuccin", "nord", "gruvbox", "tokyo-night", "rose-pine", "kanagawa", "everforest" })
            Check(AppearanceThemeCatalog.Find("theme:" + legacyId) is { IsLight: false }, $"La clave heredada theme:{legacyId} se resuelve correctamente");

        // Every single built-in theme must pass WCAG AA contrast (>= 4.5) for Text, Muted, and AccentText.
        foreach (var theme in all)
        {
            var textOnCanvas = AppearanceThemeCatalog.ContrastRatio(theme.Surface[5], theme.Surface[0]);
            var textOnSurface = AppearanceThemeCatalog.ContrastRatio(theme.Surface[5], theme.Surface[2]);
            var textOnRaised = AppearanceThemeCatalog.ContrastRatio(theme.Surface[5], theme.Surface[3]);
            var mutedOnCanvas = AppearanceThemeCatalog.ContrastRatio(theme.Surface[6], theme.Surface[0]);
            var mutedOnSurface = AppearanceThemeCatalog.ContrastRatio(theme.Surface[6], theme.Surface[2]);

            Check(textOnCanvas >= 4.5 && textOnSurface >= 4.5 && textOnRaised >= 4.5,
                $"Tema '{theme.Name}' cumple contraste AA en texto principal (canvas={textOnCanvas:F2}, surface={textOnSurface:F2}, raised={textOnRaised:F2})");
            Check(mutedOnCanvas >= 4.5 && mutedOnSurface >= 4.5,
                $"Tema '{theme.Name}' cumple contraste AA en texto atenuado (canvas={mutedOnCanvas:F2}, surface={mutedOnSurface:F2})");

            var resources = new ResourceDictionary();
            AppearancePaletteService.Apply(resources, highContrast: false, theme.Key, theme.Key);
            Check((resources["IsLightTheme"] is true) == theme.IsLight, $"Apply marca IsLightTheme={theme.IsLight} para '{theme.Name}'");

            var accentTextBrush = (SolidColorBrush)resources["AccentTextBrush"];
            var accentTextHex = $"#{accentTextBrush.Color.R:X2}{accentTextBrush.Color.G:X2}{accentTextBrush.Color.B:X2}";
            var accentContrast = AppearanceThemeCatalog.ContrastRatio(accentTextHex, theme.Accent);
            Check(accentContrast >= 4.5, $"Tema '{theme.Name}' tiene contraste legible sobre el acento ({accentContrast:F2})");

            var playBrush = (SolidColorBrush)resources["PlayBrush"];
            var playTextBrush = (SolidColorBrush)resources["PlayTextBrush"];
            var playHex = $"#{playBrush.Color.R:X2}{playBrush.Color.G:X2}{playBrush.Color.B:X2}";
            var playTextHex = $"#{playTextBrush.Color.R:X2}{playTextBrush.Color.G:X2}{playTextBrush.Color.B:X2}";
            Check(AppearanceThemeCatalog.ContrastRatio(playHex, playTextHex) >= 7.0,
                $"Tema '{theme.Name}' mantiene el botón Jugar legible sin blanco sobre blanco");
        }

        Check(AppearancePaletteService.IsLightSurface("theme:catppuccin-latte")
            && AppearancePaletteService.IsLightSurface("theme:white")
            && !AppearancePaletteService.IsLightSurface("theme:nord")
            && !AppearancePaletteService.IsLightSurface("charcoal"),
            "IsLightSurface distingue superficies claras y oscuras");

        return Task.CompletedTask;
    }

    private static async Task RunAdaptiveContrastChecksAsync()
    {
        static BitmapSource MakeSolidBitmap(byte r, byte g, byte b, int w = 160, int h = 90)
        {
            var stride = w * 4;
            var pixels = new byte[stride * h];
            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = b; pixels[i + 1] = g; pixels[i + 2] = r; pixels[i + 3] = 255;
            }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            bmp.Freeze();
            return bmp;
        }

        static BitmapSource MakeDarkWithBrightDetail(int w = 160, int h = 90)
        {
            var stride = w * 4;
            var pixels = new byte[stride * h];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var offset = y * stride + x * 4;
                // 25% of pixels in text zones are bright white highlights on an otherwise near-black image.
                var bright = (x % 4 == 0);
                var val = bright ? (byte)250 : (byte)8;
                pixels[offset] = val; pixels[offset + 1] = val; pixels[offset + 2] = val; pixels[offset + 3] = 255;
            }
            var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            bmp.Freeze();
            return bmp;
        }

        var darkImg = MakeSolidBitmap(10, 10, 12);
        var brightImg = MakeSolidBitmap(245, 245, 248);
        var highlightImg = MakeDarkWithBrightDetail();

        var darkOnDarkTheme = AdaptiveContrastService.MeasureBitmap(darkImg, isLight: false);
        var brightOnDarkTheme = AdaptiveContrastService.MeasureBitmap(brightImg, isLight: false);
        var highlightOnDarkTheme = AdaptiveContrastService.MeasureBitmap(highlightImg, isLight: false);

        Check(darkOnDarkTheme.RecommendedScrimOpacity is >= AdaptiveContrastService.MinScrimOpacity and <= AdaptiveContrastService.MaxScrimOpacity
            && brightOnDarkTheme.RecommendedScrimOpacity is >= AdaptiveContrastService.MinScrimOpacity and <= AdaptiveContrastService.MaxScrimOpacity,
            "La profundidad del velo queda acotada entre 0,42 y 0,88");
        Check(brightOnDarkTheme.RecommendedScrimOpacity > darkOnDarkTheme.RecommendedScrimOpacity + 0.35,
            "En tema oscuro, una imagen clara recibe mucho más sombreado que una oscura");
        Check(highlightOnDarkTheme.RecommendedScrimOpacity > darkOnDarkTheme.RecommendedScrimOpacity + 0.15,
            "Una imagen oscura con detalle brillante aumenta el sombreado gracias al percentil alto");

        var darkOnLightTheme = AdaptiveContrastService.MeasureBitmap(darkImg, isLight: true);
        var brightOnLightTheme = AdaptiveContrastService.MeasureBitmap(brightImg, isLight: true);
        Check(darkOnLightTheme.RecommendedScrimOpacity > brightOnLightTheme.RecommendedScrimOpacity + 0.35,
            "En tema claro, la polaridad se invierte: una imagen oscura recibe un velo claro más intenso");

        // Shading preference translates into percentage of adaptive need.
        Check(AdaptiveContrastService.ApplyShading(0.75, "none") == 0
            && AdaptiveContrastService.ApplyShading(0.75, "soft") < AdaptiveContrastService.ApplyShading(0.75, "normal")
            && AdaptiveContrastService.ApplyShading(0.75, "normal") < AdaptiveContrastService.ApplyShading(0.75, "strong")
            && AdaptiveContrastService.ApplyShading(0.88, "strong") <= 0.96,
            "Sombreado del fondo actúa como porcentaje de lo que la imagen necesita");

        // File-based measurement + caching.
        using var tmp = new TemporaryLibrary();
        var pngPath = Path.Combine(tmp.Root, "bright-fixture.png");
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(brightImg));
        using (var fs = File.Create(pngPath)) enc.Save(fs);

        AdaptiveContrastService.ClearCache();
        var measuredFile = await AdaptiveContrastService.MeasureFileAsync(pngPath, isLight: false);
        var cachedFile = await AdaptiveContrastService.MeasureFileAsync(pngPath, isLight: false);
        Check(Math.Abs(measuredFile.RecommendedScrimOpacity - brightOnDarkTheme.RecommendedScrimOpacity) < 0.03
            && ReferenceEquals(measuredFile, cachedFile),
            "La medición desde archivo se calcula fuera del hilo visual y se guarda en caché por archivo");
    }

    private static async Task RunConsoleBackgroundsChecksAsync()
    {
        // Theme-default follows the theme; explicit choice stays fixed.
        Check(ConsoleAmbientBackground.ResolveStyle(ConsoleAmbientBackground.ThemeDefaultStyle, "wallpaper-nord-black-moon") == "wallpaper-nord-black-moon"
            && ConsoleAmbientBackground.ResolveStyle(ConsoleAmbientBackground.ThemeDefaultStyle, "wallpaper-catppuccin-latte-color-fade") == "wallpaper-catppuccin-latte-color-fade"
            && ConsoleAmbientBackground.ResolveStyle("wallpaper-kanagawa", "wallpaper-nord-black-moon") == "wallpaper-kanagawa",
            "El fondo del tema sigue al tema activo mientras una elección explícita se conserva");

        // All 6 generated motifs normalize cleanly and render on both dark and light themes.
        Check(ConsoleThemeBackdrop.All.Count == 6, "Existen 6 motivos generados por código");
        foreach (var style in ConsoleThemeBackdrop.All)
        {
            Check(ConsoleAmbientBackground.NormalizeStyle(style) == style, $"El motivo generado '{style}' se normaliza correctamente");
            foreach (var themeKey in new[] { "theme:nord", "theme:catppuccin-latte" })
            {
                var host = new Border();
                AppearancePaletteService.Apply(host.Resources, false, themeKey, themeKey);
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen())
                    ConsoleThemeBackdrop.Draw(dc, new Size(320, 180), style, host);
                var target = new RenderTargetBitmap(320, 180, 96, 96, PixelFormats.Pbgra32);
                target.Render(visual);
                Check(target.PixelWidth == 320 && target.PixelHeight == 180, $"El motivo '{style}' se dibuja correctamente en '{themeKey}'");
            }
        }

        // Personal folder recursive scan with depth/item bounds + 500-image benchmark + 8-item LRU full cache bound.
        using var folder = new TemporaryLibrary();
        var personalRoot = Path.Combine(folder.Root, "TusFondos");
        Directory.CreateDirectory(personalRoot);
        var tinyPng = SolidPng();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 500; i++)
        {
            var sub = Path.Combine(personalRoot, $"pack-{i % 10}");
            Directory.CreateDirectory(sub);
            await File.WriteAllBytesAsync(Path.Combine(sub, $"bg-{i:D4}.png"), tinyPng);
        }
        // Too-deep file (depth 5 > maxDepth 4) should be skipped.
        var deepDir = Path.Combine(personalRoot, "d1", "d2", "d3", "d4", "d5");
        Directory.CreateDirectory(deepDir);
        await File.WriteAllBytesAsync(Path.Combine(deepDir, "too-deep.png"), tinyPng);

        var scanned500 = await PersonalBackgroundCatalogService.ScanAsync(personalRoot);
        sw.Stop();
        Check(scanned500.Count == 500 && !scanned500.Any(item => item.DisplayName == "too-deep"),
            $"El escaneo recursivo encuentra las 500 imágenes y respeta el límite de profundidad ({sw.ElapsedMilliseconds} ms)");

        var limited = await PersonalBackgroundCatalogService.ScanAsync(personalRoot, maxDepth: 4, maxItems: 50);
        Check(limited.Count == 50, "El escaneo respeta el límite máximo de imágenes");

        // Verify LRU cache bound (8 full images max) and no upscaling (32px image stays 32px).
        PersonalBackgroundCatalogService.ClearCaches();
        for (var i = 0; i < 12; i++)
        {
            var decoded = await PersonalBackgroundCatalogService.LoadFullImageAsync(scanned500[i].FullPath);
            Check(decoded is { IsFrozen: true, PixelWidth: 32 }, "La imagen decodificada queda congelada y sin ampliar");
        }
        Check(PersonalBackgroundCatalogService.CachedFullImageCount <= PersonalBackgroundCatalogService.MaxFullCacheEntries,
            $"La caché de imágenes de fondo queda acotada a {PersonalBackgroundCatalogService.MaxFullCacheEntries} elementos");

        // Verify Steam profile background parsing (classes 3 and 13).
        var bgJson = """
            {"response":{"definitions":[
              {"appid":1091500,"defid":7001,"community_item_class":13,"active":true,
               "community_item_data":{"item_title":"Night City Loop","item_image_large":"@S@.jpg","item_movie_mp4":"@A@.mp4","item_movie_mp4_small":"@B@.mp4","animated":true}},
              {"appid":1091500,"defid":7002,"community_item_class":3,"active":true,
               "community_item_data":{"item_title":"Badlands Still","item_image_large":"@S@.jpg"}}
            ],"total_count":2}}
            """.Replace("@S@", StillHash).Replace("@A@", AvatarHashA).Replace("@B@", AvatarHashB);
        var bgPage = SteamCommunityItemParser.ParseRewardItems(Encoding.UTF8.GetBytes(bgJson));
        Check(bgPage is { Items.Count: 2 }
            && bgPage.Items[0].HasVideo
            && bgPage.Items[0].PreferredVideoFile(preferSmall: true) == AvatarHashB + ".mp4"
            && bgPage.Items[0].PreferredVideoFile(preferSmall: false) == AvatarHashA + ".mp4"
            && !bgPage.Items[1].HasVideo,
            "Los fondos de perfil de Steam (clases 3 y 13) se analizan con preferencia por _small en 1080p");
    }

    private static async Task RunAvatarLibraryChecksAsync()
    {
        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        var active = await library.Store.GetActiveLocalProfileAsync();

        // 1. UserAvatarLibraryService deduplication by SHA-256 + newest-first order.
        var imgA = Path.Combine(library.Root, "a.png");
        var imgB = Path.Combine(library.Root, "b.png");
        var bytesA = SolidPng();
        var bytesB = SolidJpeg();
        await File.WriteAllBytesAsync(imgA, bytesA);
        await File.WriteAllBytesAsync(imgB, bytesB);

        var entryA1 = await UserAvatarLibraryService.AddFileAsync(library.Root, imgA);
        await Task.Delay(25);
        var entryB = await UserAvatarLibraryService.AddFileAsync(library.Root, imgB);
        await Task.Delay(25);
        var entryA2 = await UserAvatarLibraryService.AddFileAsync(library.Root, imgA);

        var listed = UserAvatarLibraryService.List(library.Root);
        Check(listed.Count == 2 && entryA1.Hash == entryA2.Hash && listed[0].Hash == entryA1.Hash && listed[1].Hash == entryB.Hash,
            "Tus imágenes deduplica por huella SHA-256 y ordena de más reciente a más antigua");

        // 2. Protected deletion when referenced by a profile.
        await library.Store.SetLocalProfilePreferencesAsync(active.Id, new Dictionary<string, string>
        {
            [UserAvatarLibraryService.SourceHashPreferenceKey] = entryA1.Hash
        });
        var blocked = await UserAvatarLibraryService.TryDeleteAsync(library.Store, entryA1.Hash);
        Check(!blocked.Deleted && blocked.BlockingProfileName == active.Name,
            "Borrar una imagen de Tus imágenes queda bloqueado si un perfil la usa");

        var deletedB = await UserAvatarLibraryService.TryDeleteAsync(library.Store, entryB.Hash);
        Check(deletedB.Deleted && UserAvatarLibraryService.List(library.Root).Count == 1,
            "Una imagen no usada por ningún perfil se puede borrar de Tus imágenes");

        // 3. Synthetic Steam avatarcache + Follow Steam Avatar (animated -> fallback to fixed).
        var steamId = "76561198000000099";
        await library.Store.SetPreferenceAsync("steam.id", steamId);
        var fakeSteamRoot = Path.Combine(library.Root, "FakeSteam");
        var avatarCacheDir = Path.Combine(fakeSteamRoot, "config", "avatarcache");
        Directory.CreateDirectory(avatarCacheDir);
        var fixedCachePath = Path.Combine(avatarCacheDir, steamId + ".png");
        await File.WriteAllBytesAsync(fixedCachePath, bytesA);
        Check(SteamInstallationScanner.AccountAvatarCache(steamId, fakeSteamRoot) == fixedCachePath,
            "El avatar fijo de Steam se detecta desde config/avatarcache sin red");

        var gifBytes = BuildGif(8, 8, new GifFrame(0, 0, 0, 8, 8, 5, 1), new GifFrame(1, 0, 0, 8, 8, 5, 1));
        var hasAnimatedEquipped = true;
        using var syncHttp = new HttpClient(new FakeHandler((req, _) =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("GetProfileItemsEquipped", StringComparison.Ordinal))
            {
                var body = hasAnimatedEquipped
                    ? "{\"response\":{\"animated_avatar\":{\"communityitemid\":\"1\",\"appid\":1091500,\"image_small\":\"" + AvatarHashA + ".gif\",\"item_title\":\"SyncGif\"},\"avatar_frame\":{}}}"
                    : "{\"response\":{\"animated_avatar\":{},\"avatar_frame\":{}}}";
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
            if (url.EndsWith(".gif", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gifBytes) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var catalog = new SteamCommunityItemCatalog(library.Root, syncHttp);
        await SteamAvatarSyncService.SetFollowSteamAvatarAsync(library.Store, active.Id, true);

        var updatedAnimated = await SteamAvatarSyncService.SyncIfDueAsync(
            library.Store, active, MediaSettingsSnapshot.Defaults, catalog, fakeSteamRoot, force: true);
        var refreshed1 = await library.Store.GetActiveLocalProfileAsync();
        Check(updatedAnimated && refreshed1.AvatarPath == LocalProfileAvatarStorage.AnimatedRelativePathFor(active.Id),
            "Seguir mi avatar de Steam descarga y aplica el avatar animado de la cuenta");

        // Throttled: within 24h without force, it skips.
        var skippedThrottle = await SteamAvatarSyncService.SyncIfDueAsync(
            library.Store, refreshed1, MediaSettingsSnapshot.Defaults, catalog, fakeSteamRoot, force: false);
        Check(!skippedThrottle, "La comprobación automática de Steam se limita como máximo a una vez al día");

        // When animated avatar disappears, falls back to fixed avatarcache picture.
        hasAnimatedEquipped = false;
        var fellBack = await SteamAvatarSyncService.SyncIfDueAsync(
            library.Store, refreshed1, MediaSettingsSnapshot.Defaults, catalog, fakeSteamRoot, force: true);
        var refreshed2 = await library.Store.GetActiveLocalProfileAsync();
        Check(fellBack && refreshed2.AvatarPath == LocalProfileAvatarStorage.RelativePathFor(active.Id),
            "Si el avatar animado de Steam desaparece, el perfil vuelve automáticamente al fijo de avatarcache");

        // 4. Non-destructive GIF crop metadata + sidecar + ImageBrush.Viewbox rendering.
        var rawGif = Path.Combine(library.Root, "raw-crop.gif");
        await File.WriteAllBytesAsync(rawGif, gifBytes);
        var cropMeta = AvatarCropMetadataWpf.FromCropRect(new Rect(-100, -50, 600, 600), 420);
        Check(!cropMeta.IsIdentity && cropMeta.X > 0.1 && cropMeta.Width < 0.8,
            "AvatarCropMetadata convierte el encuadre del visor a coordenadas normalizadas");
        await LocalProfileAvatarWriter.SaveAnimatedAsync(library.Store, refreshed2, refreshed2.Name, rawGif, cropMeta);
        var savedGifPath = LocalProfileAvatarStorage.GetFullPath(library.Root, refreshed2 with { AvatarPath = LocalProfileAvatarStorage.AnimatedRelativePathFor(active.Id) });
        var loadedSidecar = AvatarCropMetadata.LoadSidecar(savedGifPath);
        Check((await File.ReadAllBytesAsync(savedGifPath)).SequenceEqual(gifBytes)
            && loadedSidecar is not null && Math.Abs(loadedSidecar.Width - cropMeta.Width) < 0.001,
            "Guardar un GIF recortado conserva intacto el GIF original y persiste el encuadre en metadatos");
        var croppedBrush = AnimatedAvatar.CreateBrush(savedGifPath, 64, animate: false);
        Check(croppedBrush is { ViewboxUnits: BrushMappingMode.RelativeToBoundingBox }
            && Math.Abs(croppedBrush.Viewbox.Width - cropMeta.Width) < 0.01,
            "AnimatedAvatar aplica el recorte guardado en Viewbox al dibujar el GIF");

        // 5. Steam avatar frame persistence.
        var frameFile = Path.Combine(library.Root, "Cache", "SteamCommunityItems", "files", "1091500", "frame.png");
        Directory.CreateDirectory(Path.GetDirectoryName(frameFile)!);
        await File.WriteAllBytesAsync(frameFile, bytesA);
        await SteamAvatarSyncService.SetAvatarFrameAsync(library.Store, active.Id, frameFile);
        var readFrame = await SteamAvatarSyncService.GetAvatarFramePathAsync(library.Store, active.Id);
        Check(string.Equals(readFrame, frameFile, StringComparison.OrdinalIgnoreCase),
            "El marco de avatar de Steam se guarda y recupera por perfil");
    }

    private static int RunProfileWizardChecks()
    {
        Application? app = null;
        try
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var xaml = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
            var start = xaml.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
            app.Resources = (ResourceDictionary)XamlReader.Parse(
                "<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:sys=\"clr-namespace:System;assembly=mscorlib\" xmlns:shell=\"clr-namespace:System.Windows.Shell;assembly=PresentationFramework\">"
                + xaml[start..xaml.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            var task = CheckProfileWizardAsync();
            while (!task.IsCompleted)
            {
                var frame = new DispatcherFrame();
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
            task.GetAwaiter().GetResult();
            Console.WriteLine($"PASS: {_checks} profile wizard checks.");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        finally { app?.Shutdown(); }
    }

    private static async Task CheckProfileWizardAsync()
    {
        // Pure ProfileLook custom theme persistence check.
        var initialLook = ProfileLook.NewProfile;
        var customLook = initialLook with { Theme = "custom:oled|amber", Style = ConsoleThemeBackdrop.Waves, GameArt = false };
        var prefs = customLook.ToPreferences(initialLook, newProfile: false);
        Check(prefs["controller.appearance.surface"] == "oled"
            && prefs["controller.appearance.accent"] == "amber"
            && prefs[ConsoleAmbientBackground.PreferenceKey] == ConsoleThemeBackdrop.Waves
            && prefs["controller.background.mode"] == "ambient",
            "ProfileLook guarda una combinación personalizada de superficie y acento junto con un motivo generado");

        using var library = new TemporaryLibrary();
        await library.Store.InitializeAsync();
        using var offlineHttp = new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        using var steam = new SteamWebApiClient(offlineHttp);
        var vm = new MainViewModel(library.Store, new GameLaunchService(library.Store),
            new SteamIntegrationService(library.Store, steam), new SteamCredentialStore(library.Store), library.DatabasePath);
        vm.ApplyOffersFeed(new OfferFeedSnapshot([], DateTimeOffset.UtcNow, false, "Fixture"));

        var window = new ControllerWindow(library.Store, vm, _ => { }, _ => { })
        {
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000, SkipProfileSelector = true
        };
        window.Show();
        try
        {
            await WaitUntilAsync(() => Task.FromResult(
                ((FrameworkElement)typeof(ControllerWindow).GetField("_shell", AvatarUiFlags)!.GetValue(window)!).IsVisible
                && !(bool)typeof(ControllerWindow).GetField("_consoleProfileEntryRequired", AvatarUiFlags)!.GetValue(window)!
                && !(bool)typeof(ControllerWindow).GetField("_consoleProfileSigningIn", AvatarUiFlags)!.GetValue(window)!), TimeSpan.FromSeconds(20));

            Button? Tagged(string tag) { window.UpdateLayout(); return ControllerDescendants(window).OfType<Button>().FirstOrDefault(b => Equals(b.Tag, tag)); }

            // 1. Open Quick Menu and verify "Cambiar tema" shortcut exists and opens directly without progress dots.
            typeof(ControllerWindow).GetMethod("QuickMenu", AvatarUiFlags)!.Invoke(window, null);
            await WaitUntilAsync(() => Task.FromResult(Tagged("quick-menu-icon:QuickChangeTheme") is not null), TimeSpan.FromSeconds(10));
            Tagged("quick-menu-icon:QuickChangeTheme")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(Tagged("profile-look-save") is not null), TimeSpan.FromSeconds(10));

            var progressInQuickTheme = ControllerDescendants(window).OfType<FrameworkElement>().FirstOrDefault(e => Equals(e.Tag, "profile-wizard-progress"));
            Check(progressInQuickTheme is null, "Cambiar tema desde el menú rápido abre el paso visual sin puntos de progreso");
            Check(Tagged("profile-look-palette:theme:catppuccin-latte") is not null
                && Tagged("profile-look-palette:custom-editor") is not null,
                "El selector de temas muestra los temas claros y el mosaico Personalizado");

            // Select a theme, then press Back to cancel: saved preferences must remain untouched!
            Tagged("profile-look-palette:theme:catppuccin-latte")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(150);
            typeof(ControllerWindow).GetMethod("Back", AvatarUiFlags)!.Invoke(window, null);
            await WaitUntilAsync(() => Task.FromResult(Tagged("profile-look-save") is null), TimeSpan.FromSeconds(10));
            Check(await library.Store.GetPreferenceAsync("controller.appearance.surface") != "theme:catppuccin-latte",
                "Cancelar con B en Cambiar tema restaura y no guarda el tema descartado");

            // 2. Open "Cambiar tema" again, pick light theme + generated backdrop, and Save.
            typeof(ControllerWindow).GetMethod("QuickMenu", AvatarUiFlags)!.Invoke(window, null);
            await WaitUntilAsync(() => Task.FromResult(Tagged("quick-menu-icon:QuickChangeTheme") is not null), TimeSpan.FromSeconds(10));
            Tagged("quick-menu-icon:QuickChangeTheme")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(() => Task.FromResult(Tagged("profile-look-save") is not null), TimeSpan.FromSeconds(10));
            Tagged("profile-look-palette:theme:flexoki-light")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            Tagged("profile-look-save")!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await WaitUntilAsync(async () => await library.Store.GetPreferenceAsync("controller.appearance.surface") == "theme:flexoki-light", TimeSpan.FromSeconds(10));
            Check(window.Resources["IsLightTheme"] is true,
                "Guardar un tema claro desde Cambiar tema lo persiste y aplica inmediatamente en Console");
        }
        finally { window.Close(); }
    }
}
