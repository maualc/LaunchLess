using LaunchLess.Desktop;
using LaunchLess.Desktop.Models.Epic;
using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Epic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Markup;

internal static partial class Program
{
    private static int _checks;
    [STAThread]
    public static int Main(string[] args)
    {
        // runs of the checks must not write into the real trailer log
        LaunchLess.Desktop.Services.Media.TrailerPreviewLog.DirectoryOverride = Path.Combine(Path.GetTempPath(), "LaunchLess-check-logs");
        if (args.Contains("--library-session-features"))
            return RunDesktopSettingsChecks(CheckLibrarySessionFeaturesAsync, "library and session features");
        if (args.Contains("--quick-wins")) return RunDesktopSettingsChecks(RunQuickWinsChecksAsync, "quick wins");
        if (args.Contains("--plugins"))
        {
            var hostExeArg = args.FirstOrDefault(a => a.StartsWith("--plugin-host-exe=", StringComparison.Ordinal))?["--plugin-host-exe=".Length..];
            var sampleDllArg = args.FirstOrDefault(a => a.StartsWith("--sample-plugin-dll=", StringComparison.Ordinal))?["--sample-plugin-dll=".Length..];
            try { RunPluginChecksAsync(hostExeArg, sampleDllArg).GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} plugin checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--offer-artwork"))
        {
            try { RunOfferArtworkChecks(); Console.WriteLine($"PASS: {_checks} offer artwork checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--library-presentation"))
        {
            try { RunLibraryPresentationChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} library presentation checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--desktop-gallery")) return RunDesktopMediaGalleryChecks();
        if (args.Contains("--tray-memory")) return RunTrayMemoryChecks();
        if (args.Contains("--game-launch-scene")) return RunControllerHomeFocusChecks(launchOnly: true);
        if (args.Contains("--console-screenshots")) return RunControllerHomeFocusChecks(screenshotsOnly: true);
        if (args.Contains("--console-home-tiles")) return RunConsoleHomeTileChecks();
        if (args.Contains("--console-wishlist")) return RunConsoleWishlistChecks();
        if (args.Contains("--console-captures")) return RunConsoleCaptureChecks();
        if (args.Contains("--profile-picker")) return RunProfilePickerChecks();
        if (args.Contains("--desktop-profile-ui")) return RunDesktopProfileUiChecks();
        if (args.Contains("--desktop-emulation-ui")) return RunDesktopSettingsChecks(CheckDesktopEmulationAsync, "desktop emulation UI");
        if (args.Contains("--news-settings-ui")) return RunDesktopSettingsChecks(CheckDesktopNewsFeedSettingsAsync, "desktop news settings");
        if (args.Contains("--game-overlay-controller")) return RunDesktopSettingsChecks(CheckGameOverlayControllerAsync, "game overlay controller");
        if (args.Contains("--game-overlay")) return RunDesktopSettingsChecks(CheckGameOverlayAsync, "game overlay");
        if (args.Contains("--desktop-news-ui")) return RunDesktopSettingsChecks(CheckDesktopNewsPageAndMoreMenuAsync, "desktop news page and more menu");
        if (args.Contains("--desktop-browser-ui")) return RunDesktopSettingsChecks(CheckDesktopBrowserAsync, "desktop embedded browser");
        if (args.Contains("--search-box-focus")) return RunDesktopSettingsChecks(CheckSearchBoxFocusAsync, "search box outside-click focus");
        if (args.Contains("--speedtest")) return RunSpeedTestChecks(args.FirstOrDefault(a => a.StartsWith("--capture-dir=", StringComparison.Ordinal))?["--capture-dir=".Length..]);
        if (args.Contains("--speedtest-live")) return RunSpeedTestLiveChecks();
        if (args.Contains("--desktop-hover")) return RunDesktopHoverPreviewChecks();
        if (args.Contains("--friends")) return RunFriendsChecks();
        if (args.Contains("--friends-ui")) return RunFriendsUiChecks();
        if (args.Contains("--friends-sign-in")) return RunFriendsUiChecks(signInOnly: true);
        if (args.Contains("--steam-friend-chat")) return RunFriendsUiChecks(steamChatOnly: true);
        if (args.Contains("--steam-library-comparison")) return RunFriendsUiChecks(comparisonOnly: true);
        if (args.Contains("--friends-console")) return RunFriendsConsoleChecks();
        if (args.Contains("--friends-live")) return RunFriendsLiveChecks();
        if (args.Contains("--console-input")) return RunConsoleInputChecks();
        if (args.Contains("--console-capture-video")) return RunConsoleCaptureVideoChecks();
        if (args.Contains("--desktop-captures-ui")) return RunDesktopCapturesUiChecks();
        if (args.Contains("--news-catalog")) { try { RunNewsCatalogChecks(); Console.WriteLine($"PASS: {_checks} comprobaciones del catálogo de noticias."); return 0; } catch (Exception error) { Console.Error.WriteLine(error); return 1; } }
        if (args.Contains("--news-feeds-live")) { try { RunNewsFeedsLiveChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} comprobaciones de las fuentes de noticias en vivo."); return 0; } catch (Exception error) { Console.Error.WriteLine(error); return 1; } }
        if (args.Contains("--console-idle")) return RunControllerHomeFocusChecks(idleOnly: true);
        if (args.Contains("--video-playback")) return RunVideoPlaybackChecksWithApplicationLoop();
        if (args.Contains("--steam-trailer-live")) return RunSteamTrailerLiveChecksWithApplicationLoop();
        if (args.Length >= 1 && args[0] == "--console-trailer-end-live") return RunConsoleTrailerEndLiveChecks(args.Length > 1 ? args[1] : "3241660");
        if (args.Contains("--video-playback-diagnostic")) return RunVideoPlaybackDiagnosticWithApplicationLoop();
        if (args.Contains("--game-install"))
        {
            try { RunGameInstallChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} game installation checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--cover-actions-ui")) return RunCoverActionUiChecks();
        if (args.Contains("--amazon-validation")) return RunAmazonValidation();
        if (args.Contains("--amazon-downloads"))
        {
            try { RunAmazonDownloadChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} comprobaciones de descargas Amazon."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--account-library"))
        {
            try { RunAccountLibraryChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} account library checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--store-libraries"))
        {
            try { RunStoreLibraryChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} store library checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--xbox-itch-ui"))
            return RunXboxItchUiChecks(args.FirstOrDefault(a => a.StartsWith("--capture-dir=", StringComparison.Ordinal))?["--capture-dir=".Length..]);
        if (args.Contains("--rom-emulation"))
        {
            try { RunRomEmulationChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} ROM emulation and RetroAchievements checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--emulation-plan"))
        {
            try { RunEmulationPlanChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} emulation plan E0-E8 checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--message-boxes")) return RunMessageBoxChecks();
        if (args.Contains("--startup-diagnostics"))
        {
            var written = false;
            var message = StartupDiagnostics.CreateFailureMessage(new InvalidOperationException("synthetic"), "synthetic.log", (path, text) => written = path == "synthetic.log" && text.Contains("synthetic"));
            Check(written && message.Contains("synthetic.log"), "El diagnóstico de arranque conserva la ruta del registro");
            var fallback = StartupDiagnostics.CreateFailureMessage(new InvalidOperationException("synthetic"), "synthetic.log", (_, _) => throw new System.IO.IOException());
            Check(fallback.Contains("could not be written"), "El diagnóstico de arranque conserva una salida cuando falla el registro");
            Console.WriteLine($"PASS: {_checks} startup diagnostics checks.");
            return 0;
        }
        if (args.Length == 1 && args[0] == "--download-contracts")
        {
            try { RunDownloadContractChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} download contract checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--download-queue-recovery"))
        {
            try { RunDownloadQueueRecoveryChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} download queue recovery checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--epic-recents"))
        {
            try { RunEpicRecentChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} comprobaciones de recientes de Epic."); return 0; }
            catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
        }
        if (args.Contains("--startup")) return RunStartupChecks();
        if (args.Contains("--media-settings")) return RunStartupChecks(mediaSettingsOnly: true);
        if (args.Contains("--localized-selectors")) return RunStartupChecks(localizationOnly: true);
        if (args.Contains("--storefronts")) return RunStorefrontUiChecks();
        if (args.Contains("--storefront-rendering")) return RunStorefrontUiChecks(renderingOnly: true);
        var libraryScaleArgument = args.FirstOrDefault(argument => argument.StartsWith("--library-scale=", StringComparison.Ordinal));
        if (libraryScaleArgument is not null)
        {
            var sizeText = libraryScaleArgument["--library-scale=".Length..];
            if (int.TryParse(sizeText, out var gameCount) && gameCount is 100 or 1000 or 5000)
                return RunLibraryScaleChecks(gameCount);
            Console.Error.WriteLine("Usa --library-scale=100, --library-scale=1000 o --library-scale=5000.");
            return 2;
        }
        if (args.Contains("--persistence")) return RunIsolatedCheckGroup("persistence", RunPersistenceChecksAsync);
        if (args.Contains("--launch-return")) return RunLaunchReturnChecks();
        if (args.Contains("--library-import")) return RunIsolatedCheckGroup("library import", RunLibraryImportChecksAsync);
        if (args.Contains("--bulk-edit-table")) return RunIsolatedCheckGroup("bulk edit & table", RunBulkEditTableChecksAsync);
        if (args.Contains("--saved-filters")) return RunIsolatedCheckGroup("saved filters", RunSavedFiltersChecksAsync);
        if (args.Contains("--hltb-surprise")) return RunIsolatedCheckGroup("HLTB & surprise wheel", RunHltbSurpriseChecksAsync);
        if (args.Contains("--idle-screen-launch")) return RunIdleScreenLaunchChecks();
        if (args.Contains("--plugin-recovery")) return RunIsolatedCheckGroup("plugin recovery", RunPluginRecoveryChecksAsync);
        if (args.Contains("--download-dlc")) return RunIsolatedCheckGroup("download DLC & space", RunDownloadDlcChecksAsync);
        if (args.Contains("--launch-tools")) return RunIsolatedCheckGroup("launch companion tools", RunLaunchToolsChecksAsync);
        if (args.Contains("--cloud-saves")) return RunIsolatedCheckGroup("cloud & folder saves", RunCloudSaveChecksAsync);
        if (args.Contains("--emulation-guided")) return RunIsolatedCheckGroup("emulation guided & incremental", RunEmulationGuidedChecksAsync);
        if (args.Contains("--local-profiles")) return RunIsolatedCheckGroup("local profiles", RunLocalProfileChecksAsync);
        if (args.Contains("--profile-separation")) return RunIsolatedCheckGroup("profile separation", RunProfileSeparationChecksAsync);
        if (args.Contains("--surprise-wheel"))
        {
            try { RunSurpriseWheelChecks(); Console.WriteLine($"PASS: {_checks} Surprise me wheel checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--console-profile-avatars")) return RunConsoleProfileAvatarChecks();
        if (args.Contains("--profile-wizard")) return RunProfileWizardChecks();
        if (args.Contains("--appearance-themes")) return RunIsolatedCheckGroup("appearance themes", RunAppearanceThemesChecksAsync);
        if (args.Contains("--console-backgrounds")) return RunIsolatedCheckGroup("console backgrounds", RunConsoleBackgroundsChecksAsync);
        if (args.Contains("--adaptive-contrast")) return RunIsolatedCheckGroup("adaptive contrast", RunAdaptiveContrastChecksAsync);
        if (args.Contains("--avatar-library")) return RunIsolatedCheckGroup("avatar library", RunAvatarLibraryChecksAsync);
        if (args.Contains("--console-game-news")) return RunConsoleGameNewsChecks();
        if (args.Contains("--steam-community-items")) return RunIsolatedCheckGroup("Steam community items", RunSteamCommunityItemChecksAsync);
        if (args.Contains("--steam-game-news")) return RunIsolatedCheckGroup("Steam game news", RunSteamGameNewsChecksAsync);
        if (args.Contains("--steam-coming-soon")) return RunIsolatedCheckGroup("Steam coming soon", RunSteamComingSoonChecksAsync);
        if (args.Contains("--avatar-animation")) return RunIsolatedCheckGroup("avatar animation", RunAvatarAnimationChecksAsync);
        if (args.Contains("--console-customization"))
        {
            try { RunConsoleCustomizationChecks(); Console.WriteLine($"PASS: {_checks} console customization checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--settings-reset")) return RunIsolatedCheckGroup("settings reset", RunSettingsResetChecksAsync);
        if (args.Contains("--ux-console-analytics")) return RunIsolatedCheckGroup("UX, Console, Overlay & Analytics", RunUxConsoleOverlayAnalyticsChecksAsync);
        if (args.Contains("--storefront-service")) return RunIsolatedCheckGroup("storefront service", RunStorefrontChecksAsync);
        if (args.Contains("--organization")) return RunIsolatedCheckGroup("organization", RunOrganizationChecksAsync);
        if (args.Contains("--backup")) return RunIsolatedCheckGroup("backup", RunBackupChecksAsync);
        if (args.Contains("--metadata")) return RunIsolatedCheckGroup("metadata", RunMetadataChecksAsync);
        if (args.Contains("--sync")) return RunIsolatedCheckGroup("sync", RunSyncChecksAsync);
        if (args.Contains("--sync-ui")) return RunSyncUiChecks();
        if (args.Contains("--local-session")) return RunIsolatedCheckGroup("local sessions", RunLocalSessionChecksAsync);
        if (args.Contains("--notifications")) return RunIsolatedCheckGroup("notifications", RunNotificationChecksAsync);
        if (args.Length == 2 && args[0] == "--notifications-ui") return RunNotificationUiChecks(args[1]);
        if (args.Contains("--protocol-launch")) return RunIsolatedCheckGroup("protocol launches", RunProtocolLaunchChecksAsync);
        if (args.Contains("--launch-readiness")) return RunIsolatedCheckGroup("launch readiness", RunLaunchReadinessPolicyChecksAsync);
        if (args.Contains("--media")) return RunIsolatedCheckGroup("media", RunMediaChecksAsync);
        if (args.Contains("--epic-store-live")) return RunIsolatedCheckGroup("Epic store media (live)", RunEpicStoreLiveChecksAsync);
        if (args.Contains("--audio")) return RunIsolatedCheckGroup("audio", RunAudioChecksAsync);
        if (args.Contains("--audio-ambient")) return RunAmbientPlaybackChecks();
        if (args.Contains("--ui-sounds")) return RunUiSoundChecks();
        if (args.Contains("--console-home-wheel")) return RunConsoleHomeWheelChecks();
        if (args.Contains("--youtube-trailer")) return RunIsolatedCheckGroup("youtube-trailer", RunYouTubeTrailerChecksAsync);
        if (args.Contains("--game-saves")) return RunIsolatedCheckGroup("game-saves", RunGameSaveChecksAsync);
        if (args.Contains("--game-saves-ui")) return RunGameSaveUiChecks();
        if (args.Contains("--console-trailer-ui")) return RunGameSaveUiChecks(trailerOnly: true);
        if (args.Contains("--discovery-news"))
        {
            try { RunDiscoveryNewsChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} discovery and news checks."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
        if (args.Contains("--performance"))
        {
            try { RunPerformanceChecksAsync().GetAwaiter().GetResult(); return 0; }
            catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
        }
        if (args.Contains("--provider-language")) return RunIsolatedCheckGroup("provider languages", RunProviderLanguageChecksAsync);
        if (args.Contains("--provider-language-live")) return RunIsolatedCheckGroup("public Steam catalog languages", RunPublicSteamCatalogLanguageChecksAsync);
        if (args.Contains("--localization"))
        {
            try { RunLocalizationChecks(); Console.WriteLine($"PASS: {_checks} comprobaciones de localización."); return 0; }
            catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
        }
        if (args.Contains("--console-trophies")) return RunConsoleTrophyChecks();
        if (args.Contains("--achievement-language-ui")) return RunConsoleTrophyChecks(languageOnly: true);
        if (args.Contains("--achievement-loading-ui")) return RunConsoleTrophyChecks(loadingOnly: true);
        if (args.Contains("--steam-rarity")) return RunIsolatedCheckGroup("Steam rarity", RunSteamRarityChecksAsync);
        if (args.Contains("--fill-steam-rarity-cache")) return FillLocalSteamRarityAsync().GetAwaiter().GetResult();
        if (args.Contains("--achievements"))
        {
            try { RunAchievementChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} comprobaciones de logros."); return 0; }
            catch (Exception exception) { Console.WriteLine(exception); return 1; }
        }
        if (args.Contains("--offers"))
        {
            return RunIsolatedCheckGroup("ofertas", () => RunInSpanishAndEnglishAsync(RunOfferChecksAsync));
        }
        if (args.Contains("--playstation-offers")) return RunIsolatedCheckGroup("PlayStation offers", RunPlayStationOfferChecksAsync);
        if (args.Contains("--xbox-offers")) return RunIsolatedCheckGroup("Xbox offers", RunXboxOfferChecksAsync);
        if (args.Contains("--offer-dialogs")) return RunOfferDialogChecks();
        if (args.Contains("--offers-live"))
        {
            try { RunOfferLiveChecksAsync().GetAwaiter().GetResult(); return 0; }
            catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
        }
        if (args.Contains("--startup-loading")) return RunControllerHomeFocusChecks(loadingOnly: true);
        if (args.Contains("--controller") || args.Contains("--browser-runtime")) return RunControllerUiChecks();
        if (args.Contains("--controller-focus-outline")) return RunControllerFocusOutlineChecks();
        if (args.Contains("--sidebar-menu-density")) return RunSidebarMenuDensityChecks();
        if (args.Contains("--controller-entry-animation")) return RunControllerHomeFocusChecks(entryAnimationOnly: true);
        if (args.Contains("--controller-accessibility")) return RunControllerHomeFocusChecks(accessibilityOnly: true);
        if (args.Contains("--controller-background")) return RunControllerHomeFocusChecks(backgroundOnly: true);
        if (args.Contains("--controller-transitions")) return RunControllerHomeFocusChecks(transitionsOnly: true);
        if (args.Contains("--controller-home-focus")) return RunControllerHomeFocusChecks();
        if (args.Contains("--browser-lifecycle")) return RunControllerHomeFocusChecks(browserLifecycleOnly: true);
        if (args.Contains("--controller-navigation-focus")) return RunControllerHomeFocusChecks(navigationOnly: true);
        if (args.Contains("--store-auth"))
        {
            try { RunStoreAuthenticationChecksAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} comprobaciones de autenticación de tiendas."); return 0; }
            catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
        }
        if (args.Contains("--controller-store-banner")) return RunControllerStoreBannerChecks();
        if (args.Contains("--controller-store-navigation")) return RunControllerStoreBannerChecks(navigationOnly: true);
        if (args.Contains("--console-keyboard")) return RunConsoleKeyboardChecks();
        if (args.Contains("--resilience"))
        {
            return RunIsolatedCheckGroup("resiliencia", () => RunInSpanishAndEnglishAsync(RunResilienceChecksAsync));
        }
        if (args.Contains("--controller-library")) return ReportControllerLibrary();
        if (args.Length >= 1 && args[0] == "--window-session-fixture") return RunWindowSessionFixture(args.Length > 1 ? args[1] : "Synthetic game");
        if (args.Length >= 2 && args[0] is "--session-fixture" or "--session-fixture-parent") return RunSessionFixture(args);
        if (args.Length == 2 && args[0] == "--connect-store") return ConnectStore(args[1]);
        if (args.Contains("--achievement-import-status")) return ReadAchievementImportStatusAsync(args.Contains("--diagnose")).GetAwaiter().GetResult();
        if (args.Contains("--import-achievements"))
        {
            try { return ImportLocalAchievementsAsync().GetAwaiter().GetResult(); }
            catch { Console.WriteLine("No se completó la importación local. Se conservan las transacciones terminadas y la copia de seguridad previa."); return 2; }
        }
        if (args.Contains("--achievement-live")) return RunAchievementLiveAsync(args.Contains("--all") ? 500 : 60).GetAwaiter().GetResult();
        if (args.Contains("--steam-access") || args.Contains("--steam-achievements-live"))
        {
            try { return args.Contains("--steam-access") ? RunSteamAccessAsync().GetAwaiter().GetResult() : RunSteamAchievementsLiveAsync().GetAwaiter().GetResult(); }
            catch { Console.WriteLine("No se pudo completar la comprobación de Steam. Revisa la conexión y las credenciales locales."); return 2; }
        }
        if (args.Contains("--offers-search")) return RenderAchievementUi(offersSearchOnly: true);
        if (args.Contains("--desktop-sidebar")) return RenderAchievementUi(sidebarOnly: true);
        if (args.Contains("--render-achievements")) return RenderAchievementUi();
        if (args.Contains("--epic-live")) return LiveProbe();
        if(args.Contains("--render-epic-ui"))return RenderEpicUi();
        if (args.Contains("--epic-sync-copy"))
        {
            try { RunLiveSyncCopyAsync(args.Contains("--prepare-render")).GetAwaiter().GetResult(); return 0; }
            catch (EpicApiException exception) { Console.Error.WriteLine(exception.Message); return 1; }
            catch { Console.Error.WriteLine("No se completó la sincronización de prueba. La biblioteca original se conserva."); return 1; }
        }
        try { RunAsync().GetAwaiter().GetResult(); Console.WriteLine($"PASS: {_checks} comprobaciones."); return 0; }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
    }

    private static async Task RunAsync()
    {
        var failures = new List<string>();
        var totalGroups = 0;
        async Task RunGroup(string name, Func<Task> action)
        {
            totalGroups++;
            var before = _checks;
            try
            {
                await action();
                Console.WriteLine($"PASS [{name}]: {_checks - before} comprobaciones");
            }
            catch (Exception error)
            {
                failures.Add(name);
                Console.Error.WriteLine($"FAIL [{name}]: {error}");
            }
        }

        await RunGroup("core / Epic protocol", async () =>
        {
            RunLocalizationChecks();
            await RunBrandMigrationChecksAsync();
            var collectionLabel = new LaunchLess.Desktop.Presentation.CollectionLabelConverter();
            Check(Equals(collectionLabel.Convert(LaunchLess.Desktop.ViewModels.MainViewModel.SteamSourceFilter, typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture), "Steam"), "Etiqueta Steam sin prefijo");
            Check(Equals(collectionLabel.Convert(LaunchLess.Desktop.ViewModels.MainViewModel.EpicSourceFilter, typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture), "Epic Games"), "Etiqueta Epic sin prefijo");
            Check(Equals(collectionLabel.Convert(LaunchLess.Desktop.ViewModels.MainViewModel.EaSourceFilter, typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture), "EA"), "Etiqueta EA sin prefijo");
            Check(Equals(collectionLabel.Convert(LaunchLess.Desktop.ViewModels.MainViewModel.UbisoftSourceFilter, typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture), "Ubisoft Connect"), "Etiqueta Ubisoft Connect sin prefijo");
            Check(Equals(collectionLabel.Convert(LaunchLess.Desktop.ViewModels.MainViewModel.AmazonSourceFilter, typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture), "Amazon Games"), "Etiqueta Amazon sin prefijo");
            Check(Equals(collectionLabel.Convert("Mi colección", typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture), "Mi colección"), "Etiqueta personalizada conservada");
            Check(EpicApiClient.ParseAuthorizationCode("{\"authorizationCode\":\"abcdefghijklmnop\"}") == "abcdefghijklmnop", "Código JSON");
            await RejectAsync(() => Task.FromResult(EpicApiClient.ParseAuthorizationCode("invalid")), EpicFailure.Authentication);
            await RejectAsync(() => Task.FromResult(EpicApiClient.ParseAuthorizationCode("{\"authorizationCode\":null,\"sid\":null}")), EpicFailure.Authentication);
            using var handler = new FakeHandler((request, number) =>
            {
                if (request.RequestUri!.AbsolutePath.EndsWith("/token"))
                {
                    Check(request.Headers.Authorization?.Scheme == "Basic", "Autenticación del cliente");
                    return Json("{\"account_id\":\"account-test\",\"displayName\":\"Test\",\"access_token\":\"access-test\",\"refresh_token\":\"refresh-test\",\"expires_at\":\"2050-01-01T00:00:00Z\"}");
                }
                Check(request.Headers.Authorization?.Scheme == "Bearer", "Sesión en petición");
                if (request.RequestUri.AbsolutePath.Contains("/account/account-test")) return Json("{\"id\":\"account-test\"}");
                return request.RequestUri.Query.Contains("cursor=")
                    ? Json("{\"records\":[{\"namespace\":\"n\",\"catalogItemId\":\"c2\",\"appName\":\"app2\"}],\"responseMetadata\":{}}")
                    : Json("{\"records\":[{\"namespace\":\"n\",\"catalogItemId\":\"c\",\"appName\":\"app\"}],\"responseMetadata\":{\"nextCursor\":\"next & page\"}}");
            });
            using var http = new HttpClient(handler);
            using var api = new EpicApiClient(http);
            var authenticated = await new EpicAuthenticationService(api).AuthenticateAsync("abcdefghijklmnop");
            Check(authenticated.Items.Count == 2, "Biblioteca paginada completa");
            var renewed = await api.RenewSessionAsync(authenticated.Session.RefreshToken);
            Check(renewed.AccountId == authenticated.Session.AccountId, "Renovación");
            Check(!renewed.ToString().Contains("refresh-test"), "Sesión no revela credenciales");
            var protectedSession = EpicSessionProtector.Protect(renewed);
            Check(!System.Text.Encoding.UTF8.GetString(protectedSession).Contains("access-test"), "Sesión cifrada");
            Check(EpicSessionProtector.Unprotect(protectedSession).AccountId == renewed.AccountId, "DPAPI restaura sesión");
            using var looping = new EpicApiClient(new HttpClient(new FakeHandler((_, _) => Json("{\"records\":[],\"responseMetadata\":{\"nextCursor\":\"loop\"}}"))));
            await RejectAsync(() => looping.GetLibraryAsync(renewed), EpicFailure.Protocol);
            using var malformed = new EpicApiClient(new HttpClient(new FakeHandler((_, _) => Json("{\"records\":[]}"))));
            await RejectAsync(() => malformed.GetLibraryAsync(renewed), EpicFailure.Protocol);
            using var denied = new EpicApiClient(new HttpClient(new FakeHandler((_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("token=DO_NOT_LOG") })));
            await RejectAsync(() => denied.GetLibraryAsync(renewed), EpicFailure.Permission);
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            try { await api.GetLibraryAsync(renewed, ct: cancelled.Token); throw new Exception("Cancelación ignorada"); } catch (OperationCanceledException) { Check(true, "Cancelación"); }
        });
        await RunGroup("persistence", RunPersistenceChecksAsync);
        await RunGroup("settings reset", RunSettingsResetChecksAsync);
        await RunGroup("store authentication", RunStoreAuthenticationChecksAsync);
        await RunGroup("storefront service", RunStorefrontChecksAsync);
        await RunGroup("organization", RunOrganizationChecksAsync);
        await RunGroup("backup", RunBackupChecksAsync);
        await RunGroup("metadata", RunMetadataChecksAsync);
        await RunGroup("library presentation", RunLibraryPresentationChecksAsync);
        await RunGroup("sync", RunSyncChecksAsync);
        await RunGroup("account library", RunAccountLibraryChecksAsync);
        await RunGroup("local sessions", RunLocalSessionChecksAsync);
        await RunGroup("achievements", RunAchievementChecksAsync);
        await RunGroup("provider languages", RunProviderLanguageChecksAsync);
        await RunGroup("media", RunMediaChecksAsync);
        await RunGroup("offers (en-US/es-ES)", () => RunInSpanishAndEnglishAsync(RunOfferChecksAsync));
        await RunGroup("resilience (en-US/es-ES)", () => RunInSpanishAndEnglishAsync(RunResilienceChecksAsync));
        await RunGroup("launch return", RunLaunchReturnCoreChecksAsync);
        await RunGroup("library import", RunLibraryImportChecksAsync);
        await RunGroup("bulk edit & table", RunBulkEditTableChecksAsync);
        await RunGroup("saved filters", RunSavedFiltersChecksAsync);
        await RunGroup("HLTB & surprise wheel", RunHltbSurpriseChecksAsync);
        await RunGroup("idle screen launch", () =>
        {
            if (RunIdleScreenLaunchChecks() != 0) throw new InvalidOperationException("Fallaron las comprobaciones de idle screen launch.");
            return Task.CompletedTask;
        });
        await RunGroup("plugin recovery", RunPluginRecoveryChecksAsync);
        await RunGroup("download DLC & space", RunDownloadDlcChecksAsync);
        await RunGroup("launch companion tools", RunLaunchToolsChecksAsync);
        await RunGroup("cloud & folder saves", RunCloudSaveChecksAsync);
        await RunGroup("emulation guided & incremental", RunEmulationGuidedChecksAsync);
        await RunGroup("emulation plan E0-E8", RunEmulationPlanChecksAsync);
        await RunGroup("UX, Console, Overlay & Analytics", RunUxConsoleOverlayAnalyticsChecksAsync);
        Console.WriteLine($"Resumen: {totalGroups - failures.Count}/{totalGroups} grupos correctos; {_checks} comprobaciones completadas.");
        if (failures.Count > 0)
            throw new InvalidOperationException("Grupos con error: " + string.Join(", ", failures) + ". Consulta el diagnóstico de cada grupo.");
    }

    private static int RunIsolatedCheckGroup(string name, Func<Task> action)
    {
        var before = _checks;
        try
        {
            action().GetAwaiter().GetResult();
            Console.WriteLine($"PASS [{name}]: {_checks - before} comprobaciones");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL [{name}]: {error}");
            return 1;
        }
    }

    private static async Task RunInSpanishAndEnglishAsync(Func<Task> action)
    {
        var previousLanguage = LocalizationService.CurrentCode;
        var providerCulture = LocalizationService.ProviderCulture;
        var failures = new List<Exception>();
        try
        {
            foreach (var language in new[] { "en-US", "es-ES" })
            {
                LocalizationService.SetLanguage(language, providerCulture);
                var before = _checks;
                try
                {
                    await action();
                    Console.WriteLine($"PASS [locale {language}]: {_checks - before} comprobaciones");
                }
                catch (Exception error)
                {
                    failures.Add(new InvalidOperationException($"Falló el grupo con el idioma {language}.", error));
                    Console.Error.WriteLine($"FAIL [locale {language}]: {error}");
                }
            }
        }
        finally
        {
            LocalizationService.SetLanguage(previousLanguage, providerCulture);
        }
        if (failures.Count > 0) throw new AggregateException(failures);
    }


    private static void Check(bool value, string description) { if (!value) throw new Exception("FAIL: " + description); _checks++; }
    private static async Task RejectAsync(Func<Task> action, EpicFailure failure)
    {
        try { await action(); throw new Exception("No se rechazó una respuesta inválida"); }
        catch (EpicApiException exception) { Check(exception.Failure == failure && !exception.Message.Contains("DO_NOT_LOG"), "Error clasificado y sin datos sensibles"); }
    }
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, System.Text.Encoding.UTF8, "application/json") };
    private sealed class FakeHandler(Func<HttpRequestMessage, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        private int _requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { ct.ThrowIfCancellationRequested(); return Task.FromResult(respond(request, ++_requests)); }
    }

    private static int LiveProbe()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var source = File.ReadAllText("src/LaunchLess.Desktop.Wpf/App.xaml");
        var start = source.IndexOf("<Application.Resources>") + "<Application.Resources>".Length;
        app.Resources = (ResourceDictionary)XamlReader.Parse("<ResourceDictionary xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\">" + source[start..source.IndexOf("</Application.Resources>")] + "</ResourceDictionary>");
        app.Startup += async (_, _) =>
        {
            try
            {
                using var api = new EpicApiClient();
                var dialog = new EpicAuthenticationWindow(api);
                if (dialog.ShowDialog() != true || dialog.AuthenticationResult is not { } result) { Environment.ExitCode = 2; return; }
                var renewed = await api.RenewSessionAsync(result.Session.RefreshToken);
                await api.ValidateAccountAsync(renewed);
                if (renewed.AccountId != result.Session.AccountId) throw new Exception("La renovación cambió la identidad");
                var items = await api.GetLibraryAsync(renewed);
                var installed = new InstalledStoreScanner().Scan().Where(g => g.Store == "Epic").Select(g => g.ExternalId).ToHashSet(StringComparer.Ordinal);
                var pending = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LaunchLess", "Epic", "pending-session.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(pending)!);
                await File.WriteAllBytesAsync(pending, EpicSessionProtector.Protect(renewed));
                Directory.CreateDirectory("artifacts");
                var report = new { Authentication = true, Renewal = true, LibraryCount = items.Count, NonInstalledCount = items.Count(i => i.AppName.Length > 0 && !installed.Contains(i.AppName)), VerifiedAtUtc = DateTimeOffset.UtcNow };
                await File.WriteAllTextAsync("artifacts/epic-live-validation.json", JsonSerializer.Serialize(report));
                Console.WriteLine(JsonSerializer.Serialize(report));
                MessageBox.Show($"Epic comprobado: {report.LibraryCount} elementos, {report.NonInstalledCount} no instalados. La sesión renovada queda cifrada para el conector.", "LaunchLess · comprobación Epic");
            }
            catch (EpicApiException exception) { Console.WriteLine(exception.Message); Environment.ExitCode = 1; }
            catch { Console.WriteLine("La comprobación de Epic no pudo completarse."); Environment.ExitCode = 1; }
            finally { app.Shutdown(); }
        };
        app.Run();
        return Environment.ExitCode;
    }
}
