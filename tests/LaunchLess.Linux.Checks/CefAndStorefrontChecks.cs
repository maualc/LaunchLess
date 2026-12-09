using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Core.Platform;
using LaunchLess.Core.Services.Steam;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Models.Authentication;
using LaunchLess.Platform.Linux;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.Linux.Checks;

internal static class CefAndStorefrontChecks
{
    public static async Task RunAsync(string root, Action<bool, string> check)
    {
        var cefTestRoot = Directory.CreateDirectory(Path.Combine(root, "cef-checks")).FullName;
        CheckRuntimeDiscoveryAndSubprocess(cefTestRoot, check);
        await CheckInstallerDownloadAndVerificationAsync(cefTestRoot, check).ConfigureAwait(false);
        CheckNativeLoaderAndHelpers(cefTestRoot, check);
        CheckProfileIsolation(cefTestRoot, check);
        await CheckStorefrontWebCaptureAndPersistenceAsync(cefTestRoot, check).ConfigureAwait(false);
        Console.WriteLine("PASS: CEF OSR discovery, subprocess handoff, SHA-256 installer, profile isolation, and storefront web capture (EA/Ubisoft/Battle.net/Rockstar/Steam Web & Chat) checks.");
    }

    private static void CheckRuntimeDiscoveryAndSubprocess(string root, Action<bool, string> check)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
        var pkg = Directory.CreateDirectory(Path.Combine(root, "pkg")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(root, "appdir")).FullName;
        var overrideDir = Directory.CreateDirectory(Path.Combine(root, "override-cef")).FullName;
        var paths = XdgPlatformPaths.Resolve(home, pkg, _ => null);

        // 1. Subprocess detection
        check(CefRuntimeInstaller.IsSubprocessInvocation(["--cef-subprocess"]),
            "IsSubprocessInvocation must detect explicit --cef-subprocess flag.");
        check(CefRuntimeInstaller.IsSubprocessInvocation(["--type=renderer", "--lang=en-US"]),
            "IsSubprocessInvocation must detect Chromium --type=renderer subprocesses.");
        check(CefRuntimeInstaller.IsSubprocessInvocation(["--type=gpu-process"]),
            "IsSubprocessInvocation must detect Chromium --type=gpu-process subprocesses.");
        check(CefRuntimeInstaller.IsSubprocessInvocation(["--type=utility"]),
            "IsSubprocessInvocation must detect Chromium --type=utility subprocesses.");
        check(CefRuntimeInstaller.IsSubprocessInvocation(["--type=gpu-broker"]),
            "IsSubprocessInvocation must detect arbitrary Chromium --type=* subprocesses (e.g. gpu-broker).");
        check(CefRuntimeInstaller.IsSubprocessInvocation(["--type=audio"]),
            "IsSubprocessInvocation must detect Chromium --type=audio subprocesses.");
        check(!CefRuntimeInstaller.IsSubprocessInvocation(["--gamescope", "--console"]),
            "IsSubprocessInvocation must ignore normal LaunchLess application flags.");
        check(!CefRuntimeInstaller.TryRunSubprocess(["--gamescope"], out var normalExit, paths) && normalExit == 0,
            "TryRunSubprocess must return false immediately for non-subprocess launches.");

        // 2. Priority detection: env override > AppImage > Flatpak > UserManaged > System
        var appImageCef = Path.Combine(appDir, "usr", "lib", "cef");
        var appImageLib = Path.Combine(appImageCef, "libcef.so");
        var overrideLib = Path.Combine(overrideDir, "libcef.so");
        var flatpakLib = Path.Combine(Path.GetFullPath("/app/lib/cef"), "libcef.so");
        var flatpakInfo = "/.flatpak-info";
        var zypakBin = "/app/bin/zypak-wrapper";

        var fakeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { appImageLib, overrideLib };
        var fakeDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { appImageCef, overrideDir };

        var envDetected = CefRuntimeInstaller.Detect(
            paths,
            key => key switch
            {
                CefRuntimeInstaller.EnvOverrideVariable => overrideDir,
                "APPDIR" => appDir,
                _ => null
            },
            f => fakeFiles.Contains(f),
            d => fakeDirs.Contains(d));
        check(envDetected is { Source: CefInstallSource.EnvironmentOverride } && envDetected.LibCefPath == Path.GetFullPath(overrideLib),
            "LAUNCHLESS_CEF_DIR override must take highest priority.");

        var appImageDetected = CefRuntimeInstaller.Detect(
            paths,
            key => key == "APPDIR" ? appDir : null,
            f => fakeFiles.Contains(f),
            d => fakeDirs.Contains(d));
        check(appImageDetected is { Source: CefInstallSource.BundledAppImage } && appImageDetected.LibCefPath == Path.GetFullPath(appImageLib),
            "AppImage $APPDIR/usr/lib/cef must be detected when env override is absent.");

        var flatpakFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { flatpakLib, flatpakInfo, zypakBin };
        var flatpakDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath("/app/lib/cef") };
        var flatpakDetected = CefRuntimeInstaller.Detect(
            paths,
            key => key == "FLATPAK_ID" ? "io.github.launchless.LaunchLess" : null,
            f => flatpakFiles.Contains(f),
            d => flatpakDirs.Contains(d));
        check(flatpakDetected is { Source: CefInstallSource.BundledFlatpak, UseZypak: true },
            "Flatpak /app/lib/cef must be detected with zypak enabled when zypak-wrapper exists.");

        // 3. Subprocess command-line builder (with and without zypak)
        var psiNormal = CefRuntimeInstaller.BuildSubprocessStartInfo(appImageDetected!, "/usr/bin/launchless", ["--type=renderer"]);
        check(psiNormal.FileName == "/usr/bin/launchless"
            && psiNormal.ArgumentList.SequenceEqual(["--cef-subprocess", "--type=renderer"])
            && (psiNormal.Environment["LD_LIBRARY_PATH"]?.Contains(appImageDetected!.RootDirectory, StringComparison.Ordinal) ?? false),
            "BuildSubprocessStartInfo must pass --cef-subprocess and prepend CEF directory to LD_LIBRARY_PATH.");

        var psiZypak = CefRuntimeInstaller.BuildSubprocessStartInfo(flatpakDetected!, "/app/bin/launchless");
        check(psiZypak.FileName.Contains("zypak-wrapper", StringComparison.Ordinal)
            && psiZypak.ArgumentList.SequenceEqual(["/app/bin/launchless", "--cef-subprocess"]),
            "BuildSubprocessStartInfo must wrap subprocess execution with zypak-wrapper in Flatpak.");

        // 4. Architecture and Spotify index parsing
        check(CefRuntimeInstaller.GetCurrentLinuxCefArchitecture(System.Runtime.InteropServices.Architecture.X64) == "linux64",
            "x64 must map to linux64 CEF builds.");
        check(CefRuntimeInstaller.GetCurrentLinuxCefArchitecture(System.Runtime.InteropServices.Architecture.Arm64) == "linuxarm64",
            "arm64 must map to linuxarm64 CEF builds.");

        var sampleSha = new string('a', 64);
        var indexJson = $$"""
            {
              "linux64": {
                "versions": [
                  {
                    "channel": "beta",
                    "cef_version": "134.0.0+g1111111+chromium-134.0.0.0",
                    "files": [
                      { "type": "minimal", "name": "cef_beta.tar.bz2", "sha256": "{{sampleSha}}", "size": 1000 }
                    ]
                  },
                  {
                    "channel": "stable",
                    "cef_version": "133.4.2+g0852ba6+chromium-133.0.6943.127",
                    "files": [
                      { "type": "minimal", "name": "cef_binary_133.4.2_linux64_minimal.tar.bz2", "sha256": "{{sampleSha}}", "size": 95000000 }
                    ]
                  }
                ]
              }
            }
            """;
        using var indexDoc = JsonDocument.Parse(indexJson);
        var parsedRelease = CefRuntimeInstaller.ParseSpotifyIndex(indexDoc.RootElement, "linux64");
        check(parsedRelease.Version == "133.4.2+g0852ba6+chromium-133.0.6943.127"
            && parsedRelease.ExpectedSha256 == sampleSha
            && parsedRelease.ExpectedSizeBytes == 95000000,
            "ParseSpotifyIndex must skip beta entries and select the latest stable minimal tarball with SHA-256.");

        var sampleSha1 = new string('b', 40);
        var sha1IndexJson = $$"""
            {
              "linux64": {
                "versions": [
                  {
                    "channel": "stable",
                    "cef_version": "156.0.34+g69a489b+chromium-156.0.8078.129",
                    "files": [
                      { "type": "minimal", "name": "cef_binary_156.0.34_linux64_minimal.tar.xz", "sha1": "{{sampleSha1}}", "size": 262417292 }
                    ]
                  }
                ]
              }
            }
            """;
        using var sha1IndexDoc = JsonDocument.Parse(sha1IndexJson);
        var parsedSha1Release = CefRuntimeInstaller.ParseSpotifyIndex(sha1IndexDoc.RootElement, "linux64");
        check(parsedSha1Release.Version == "156.0.34+g69a489b+chromium-156.0.8078.129"
            && parsedSha1Release.ExpectedSha256 == sampleSha1
            && parsedSha1Release.DownloadUri.AbsoluteUri.EndsWith(".tar.xz", StringComparison.Ordinal),
            "ParseSpotifyIndex must accept live Spotify CDN stable minimal .tar.xz releases with SHA-1 checksums.");
    }

    private static async Task CheckInstallerDownloadAndVerificationAsync(string root, Action<bool, string> check)
    {
        var managedRoot = Path.Combine(root, "managed-cef");
        const string version = "133.4.2+g0852ba6+chromium-133.0.6943.127";

        // Build a synthetic .tar.gz with Release/libcef.so and Resources/icudtl.dat + locales/en-US.pak
        var validTarGz = BuildSyntheticTarGz([
            ($"cef_binary_{version}_linux64_minimal/Release/libcef.so", "ELF-SYNTHETIC-CEF"u8.ToArray()),
            ($"cef_binary_{version}_linux64_minimal/Resources/icudtl.dat", "ICU-DATA"u8.ToArray()),
            ($"cef_binary_{version}_linux64_minimal/Resources/locales/en-US.pak", "PAK-DATA"u8.ToArray())
        ]);
        var validSha = Convert.ToHexString(SHA256.HashData(validTarGz)).ToLowerInvariant();
        var uri = new Uri("https://cef-builds.spotifycdn.com/cef_binary_synthetic_linux64_minimal.tar.gz");

        var progressStages = new List<string>();
        var progress = new SyncProgress<CefInstallProgress>(p => progressStages.Add(p.Stage));

        using var http = new HttpClient(new StaticBytesHttpHandler(validTarGz));
        using var installer = new CefRuntimeInstaller(managedRoot, http);

        // 1. Bad SHA-256 must fail and leave managedRoot clean
        var badShaFailed = false;
        try
        {
            await installer.InstallAsync(new CefReleaseDescriptor(version, "linux64", uri, new string('0', 64), validTarGz.Length))
                .ConfigureAwait(false);
        }
        catch (InvalidDataException) { badShaFailed = true; }
        check(badShaFailed && installer.DetectManaged() is null,
            "CEF installer must reject SHA-256 mismatches and clean up staging files.");

        // 2. Valid SHA-256 must install atomically, write manifest.json & current.txt, and be discoverable
        var installed = await installer.InstallAsync(
            new CefReleaseDescriptor(version, "linux64", uri, validSha, validTarGz.Length),
            progress).ConfigureAwait(false);
        check(installed.Source == CefInstallSource.UserManaged
            && installed.Version == version
            && File.Exists(installed.LibCefPath)
            && File.Exists(Path.Combine(installed.RootDirectory, "icudtl.dat"))
            && File.Exists(Path.Combine(installed.LocalesDirectory, "en-US.pak"))
            && File.Exists(Path.Combine(installed.RootDirectory, "manifest.json")),
            "CEF installer must extract Release + Resources + locales and write manifest.json.");
        check(progressStages.Contains("Downloading") && progressStages.Contains("Verifying") && progressStages.Contains("Completed"),
            "CEF installer must report Downloading, Verifying, and Completed progress stages.");
        check(installer.DetectManaged()?.Version == version,
            "DetectManaged must locate the active version via current.txt.");

        // 3. Path traversal rejection in archive
        var evilTarGz = BuildSyntheticTarGz([("../escape.so", "BAD"u8.ToArray())]);
        var evilSha = Convert.ToHexString(SHA256.HashData(evilTarGz)).ToLowerInvariant();
        using var evilHttp = new HttpClient(new StaticBytesHttpHandler(evilTarGz));
        using var evilInstaller = new CefRuntimeInstaller(Path.Combine(root, "evil-cef"), evilHttp);
        var traversalBlocked = false;
        try
        {
            await evilInstaller.InstallAsync(new CefReleaseDescriptor("133.0.0", "linux64", uri, evilSha)).ConfigureAwait(false);
        }
        catch (InvalidDataException) { traversalBlocked = true; }
        check(traversalBlocked, "CEF installer must reject path traversal entries inside tar archives.");

        // 4. Managed removal & traversal rejection on delete
        var deleteTraversalBlocked = false;
        try { installer.RemoveManagedRuntime("../outside"); }
        catch (ArgumentException) { deleteTraversalBlocked = true; }
        check(deleteTraversalBlocked, "RemoveManagedRuntime must reject path traversal.");
        check(installer.RemoveManagedRuntime(version) && installer.DetectManaged() is null,
            "RemoveManagedRuntime must delete the managed version and clear current.txt.");
    }

    private static void CheckNativeLoaderAndHelpers(string root, Action<bool, string> check)
    {
        var missingPath = Path.Combine(root, "does-not-exist", "libcef.so");
        var loaded = CefNativeLibrary.TryLoad(missingPath, out var lib, out var error);
        check(!loaded && lib is null && !string.IsNullOrWhiteSpace(error),
            "CefNativeLibrary.TryLoad must fail gracefully with an error message when libcef.so is missing.");

        var sampleDate = new DateTimeOffset(2026, 6, 15, 12, 30, 0, TimeSpan.Zero);
        var baseTime = CefNativeHelpers.ToCefBaseTime(sampleDate);
        var roundTrip = CefNativeHelpers.FromCefBaseTime(baseTime);
        check(roundTrip is { } rt && Math.Abs((rt - sampleDate).TotalSeconds) < 1,
            "CefNativeHelpers must round-trip cef_basetime_t microseconds accurately.");

        // Pin CEF C API version 13300 and verify exact 64-bit struct sizes & field ordering so ABI drift can never silently SIGSEGV.
        check(CefNativeLibrary.TargetCefApiVersion == 13300,
            "CefNativeLibrary must pin CEF C API version 13300 for ABI stability across CEF 133-156+.");
        if (nint.Size == 8)
        {
            check(Marshal.SizeOf<cef_screen_info_t>() == 56, $"cef_screen_info_t must be 56 bytes (got {Marshal.SizeOf<cef_screen_info_t>()}).");
            check(Marshal.SizeOf<cef_key_event_t>() == 40, $"cef_key_event_t must be 40 bytes (got {Marshal.SizeOf<cef_key_event_t>()}).");
            check(Marshal.SizeOf<cef_popup_features_t>() == 48, $"cef_popup_features_t must be 48 bytes (got {Marshal.SizeOf<cef_popup_features_t>()}).");
            check(Marshal.SizeOf<cef_cookie_t>() == 152, $"cef_cookie_t must be 152 bytes (got {Marshal.SizeOf<cef_cookie_t>()}).");
            check(Marshal.SizeOf<cef_request_handler_t>() == 128, $"cef_request_handler_t must be 128 bytes (got {Marshal.SizeOf<cef_request_handler_t>()}).");
            check(Marshal.SizeOf<cef_display_handler_t>() == 128, $"cef_display_handler_t must be 128 bytes (got {Marshal.SizeOf<cef_display_handler_t>()}).");
            check(Marshal.SizeOf<cef_browser_process_handler_t>() == 96, $"cef_browser_process_handler_t must be 96 bytes (got {Marshal.SizeOf<cef_browser_process_handler_t>()}).");
            check(Marshal.SizeOf<cef_preference_manager_t>() == 80, $"cef_preference_manager_t must be 80 bytes (got {Marshal.SizeOf<cef_preference_manager_t>()}).");
            check(Marshal.SizeOf<cef_client_t>() == 192, $"cef_client_t must be 192 bytes (got {Marshal.SizeOf<cef_client_t>()}).");
            check(Marshal.SizeOf<cef_render_handler_t>() == 176, $"cef_render_handler_t must be 176 bytes (got {Marshal.SizeOf<cef_render_handler_t>()}).");
            check(Marshal.SizeOf<cef_context_menu_handler_t>() == 96, $"cef_context_menu_handler_t must be 96 bytes (got {Marshal.SizeOf<cef_context_menu_handler_t>()}).");
            check(Marshal.SizeOf<cef_dialog_handler_t>() == 48, $"cef_dialog_handler_t must be 48 bytes (got {Marshal.SizeOf<cef_dialog_handler_t>()}).");
            check(Marshal.SizeOf<cef_jsdialog_handler_t>() == 72, $"cef_jsdialog_handler_t must be 72 bytes (got {Marshal.SizeOf<cef_jsdialog_handler_t>()}).");
            check(Marshal.SizeOf<cef_permission_handler_t>() == 64, $"cef_permission_handler_t must be 64 bytes (got {Marshal.SizeOf<cef_permission_handler_t>()}).");
            check(Marshal.OffsetOf<cef_settings_t>(nameof(cef_settings_t.remote_debugging_port)).ToInt32()
                  < Marshal.OffsetOf<cef_settings_t>(nameof(cef_settings_t.uncaught_exception_stack_size)).ToInt32()
                  && Marshal.OffsetOf<cef_settings_t>(nameof(cef_settings_t.uncaught_exception_stack_size)).ToInt32()
                  < Marshal.OffsetOf<cef_settings_t>(nameof(cef_settings_t.background_color)).ToInt32(),
                "cef_settings_t field order must match CEF C API: remote_debugging_port, uncaught_exception_stack_size, background_color.");
            check(Marshal.OffsetOf<cef_request_context_t>(nameof(cef_request_context_t.get_cookie_manager)).ToInt32() == 80 + 5 * 8,
                "cef_request_context_t must embed cef_preference_manager_t (80 bytes) before is_same..get_cookie_manager.");
        }

        // Verify PolyphonicPcm16Mixer handles rapid overlapping console navigation without clipping or runaway voices.
        var mixer = new PolyphonicPcm16Mixer();
        var cue = new short[2048];
        for (var i = 0; i < cue.Length; i++)
            cue[i] = (short)(Math.Sin(i * 0.2) * 24000);
        for (var n = 0; n < 24; n++)
            mixer.Enqueue(cue, gain: 0.7f, cueKey: 0);
        check(mixer.ActiveVoiceCount > 0 && mixer.ActiveVoiceCount <= PolyphonicPcm16Mixer.MaxVoices,
            "PolyphonicPcm16Mixer must bound simultaneous voices cleanly under rapid input.");
        var frame = new short[512];
        var anySignal = false;
        var steps = 0;
        while (mixer.RenderFrame(frame) && steps++ < 64)
        {
            if (frame.Any(s => s != 0)) anySignal = true;
        }
        check(anySignal && !mixer.HasActiveVoices,
            "PolyphonicPcm16Mixer must render non-zero mixed audio and drain cleanly to idle.");
    }

    private static void CheckProfileIsolation(string root, Action<bool, string> check)
    {
        var paths = XdgPlatformPaths.Resolve(Path.Combine(root, "iso-home"), Path.Combine(root, "iso-pkg"), _ => null);
        var runtime = new CefOffscreenRuntime(paths, new CefRuntimeOptions(Path.Combine(root, "cef-cache")));

        var eaPath = runtime.GetProfileCachePath("storefront-ea");
        var ubiPath = runtime.GetProfileCachePath("storefront-ubisoft");
        var steamPath = runtime.GetProfileCachePath("storefront-steam");
        check(!string.Equals(eaPath, ubiPath, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(eaPath, steamPath, StringComparison.OrdinalIgnoreCase),
            "Each storefront profile must resolve to a distinct isolated cache directory.");
        check(Path.GetDirectoryName(ubiPath) == Path.Combine(root, "cef-cache"),
            "Chromium requires persistent storefront profiles directly under its user data directory.");

        var invalidRejected = false;
        try { _ = runtime.GetProfileCachePath("../escape"); }
        catch (ArgumentException) { invalidRejected = true; }
        check(invalidRejected, "CefOffscreenRuntime must reject path traversal in profile keys.");
    }

    private static async Task CheckStorefrontWebCaptureAndPersistenceAsync(string root, Action<bool, string> check)
    {
        // 1. Storefront profile catalog & navigation policy
        check(CefStorefrontWebCapture.Supports("EA")
            && CefStorefrontWebCapture.Supports("Ubisoft")
            && CefStorefrontWebCapture.Supports("BattleNet")
            && CefStorefrontWebCapture.Supports("Rockstar")
            && CefStorefrontWebCapture.Supports("Steam"),
            "CefStorefrontWebCapture must define profiles for EA, Ubisoft, BattleNet, Rockstar, and Steam.");
        check(CefStorefrontWebCapture.Profiles.Select(p => p.ProfileKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 5,
            "Every storefront profile must use a unique isolated CEF profile key.");
        check(CefStorefrontWebCapture.GetProfile("Steam").ChatUri == CefStorefrontWebCapture.SteamChatUri,
            "Steam profile must expose the Steam Chat URL.");

        check(CefStorefrontWebCapture.EvaluateNavigation("EA", new Uri("https://accounts.ea.com/login")) == StoreNavigationDecision.AllowOfficialPage,
            "StoreNavigationPolicy must allow official EA hosts.");
        check(CefStorefrontWebCapture.EvaluateNavigation("BattleNet", new Uri("https://accounts.google.com/o/oauth2/v2/auth")) == StoreNavigationDecision.OpenVerifiedFederatedPopup,
            "StoreNavigationPolicy must classify Google OAuth as verified federated popup.");
        check(CefStorefrontWebCapture.EvaluateNavigation("Rockstar", new Uri("https://evil.example/phish")) == StoreNavigationDecision.Reject,
            "StoreNavigationPolicy must reject untrusted domains.");

        // 2. Unit test parsers directly
        using (var eaDoc = JsonDocument.Parse("""
            {
              "data": {
                "me": {
                  "pd": "ea-1001",
                  "ownedGameProducts": {
                    "next": "",
                    "totalCount": 3,
                    "items": [
                      {
                        "originOfferId": "Origin.OFR.50.0001",
                        "product": {
                          "name": "Mass Effect Legendary Edition",
                          "gameSlug": "mass-effect-le",
                          "baseItem": { "title": "Mass Effect Legendary Edition", "baseGameSlug": "mass-effect-le", "gameType": "BASE_GAME" },
                          "gameProductUser": { "status": "ACTIVE", "ownershipMethods": ["DIRECT_PURCHASE"] }
                        }
                      },
                      {
                        "originOfferId": "Origin.OFR.50.0002",
                        "product": {
                          "name": "EA Play Subscription Game",
                          "gameSlug": "ea-play-only",
                          "baseItem": { "title": "EA Play Subscription Game", "gameType": "BASE_GAME" },
                          "gameProductUser": { "status": "ACTIVE", "ownershipMethods": ["VAULT"] }
                        }
                      },
                      {
                        "originOfferId": "Origin.OFR.50.0003",
                        "product": {
                          "name": "Trial Game",
                          "gameSlug": "trial-game",
                          "trialDetails": { "trialType": "TIMED" }
                        }
                      }
                    ]
                  }
                }
              }
            }
            """))
        {
            var (eaGames, _, _) = CefStorefrontWebCapture.ParseEaOwnedGamesPage(eaDoc.RootElement);
            check(eaGames.Count == 1 && eaGames[0].Id == "ea-game:mass-effect-le" && eaGames[0].LaunchUri.StartsWith("origin2://", StringComparison.Ordinal),
                "EA parser must include owned base games and exclude VAULT subscription-only and trial titles.");
        }

        var ubiStorage = JsonSerializer.Serialize(new
        {
            login = JsonSerializer.Serialize(new
            {
                userId = "ubi-user-7",
                nameOnPlatform = "EzioLinux",
                ticket = "ubi-ticket-abc",
                sessionId = "ubi-sid-123",
                expiration = DateTimeOffset.UtcNow.AddHours(2).ToString("O")
            }),
            remember = "\"rm-ticket-xyz\""
        });
        var ubiSession = CefStorefrontWebCapture.ParseUbisoftStoragePayload(ubiStorage);
        check(ubiSession is { UserId: "ubi-user-7", Name: "EzioLinux", RememberMeTicket: "rm-ticket-xyz" },
            "Ubisoft storage parser must extract userId, ticket, sessionId, and rememberMeTicket.");

        using (var ubiGamesDoc = JsonDocument.Parse("""
            {
              "data": {
                "viewer": {
                  "id": "ubi-user-7",
                  "ownedGames": {
                    "totalCount": 2,
                    "nodes": [
                      { "id": "1", "spaceId": "space-ac", "name": "Assassin's Creed Mirage", "viewer": { "meta": { "ownedPlatformGroups": [ { "type": "PC" } ] } } },
                      { "id": "2", "spaceId": "space-console", "name": "Console Only", "viewer": { "meta": { "ownedPlatformGroups": [ { "type": "PS5" } ] } } }
                    ]
                  }
                }
              }
            }
            """))
        {
            var ubiSnap = CefStorefrontWebCapture.ParseUbisoftLibrary(ubiGamesDoc.RootElement, ubiSession!);
            check(ubiSnap.Games.Count == 1 && ubiSnap.Games[0].Id == "uplay-space:space-ac",
                "Ubisoft library parser must keep only PC-owned games with uplay-space: IDs.");
        }

        using (var bnetGames = JsonDocument.Parse("""
            {
              "gameAccounts": [
                { "titleId": 4613486, "localizedGameName": "Diablo IV", "gameAccountStatus": "ACTIVE" },
                { "titleId": 5730135, "localizedGameName": "World of Warcraft", "gameAccountStatus": "TRIAL" }
              ]
            }
            """))
        using (var bnetClassics = JsonDocument.Parse("""{ "classicGames": [ { "localizedGameName": "Diablo II", "regionalGameFranchiseIconFilename": "diablo-ii.png" } ] }"""))
        {
            var bnetSnap = CefStorefrontWebCapture.ParseBattleNetLibrary("987654", "Thrall#1234", bnetGames.RootElement, bnetClassics.RootElement);
            check(bnetSnap.Games.Count == 2
                && bnetSnap.Games.Any(g => g.Id == "bnet:Fen" && g.LaunchUri == "battlenet://Fen")
                && bnetSnap.Games.Any(g => g.Id == "bnet:D2"),
                "Battle.net parser must map title IDs to bnet: codes, skip TRIAL accounts, and include classics.");
        }

        // Rockstar JWT & profile games parser
        var jwtPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            sub = "rsg-42",
            nickname = "ArthurMorgan",
            exp = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds()
        }))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var fakeJwt = $"eyJhbGciOiJSUzI1NiJ9.{jwtPayload}.signaturepadding1234567890abcdef";
        var (rsId, rsName, rsExp) = CefStorefrontWebCapture.ParseRockstarJwtMetadata(fakeJwt);
        check(rsId == "rsg-42" && rsName == "ArthurMorgan" && rsExp is not null,
            "Rockstar JWT parser must extract accountId, nickname, and expiry.");

        using (var rsgDoc = JsonDocument.Parse("""
            {
              "gamesOwned": [
                { "name": "rdr2", "platform": "pc", "playtimeMinutes": 120 },
                { "name": "gta5", "platform": "ps5", "playtimeMinutes": 50 }
              ]
            }
            """))
        {
            var rsgGames = new Dictionary<string, LaunchLess.Desktop.Models.AccountLibraryGame>(StringComparer.OrdinalIgnoreCase);
            CefStorefrontWebCapture.CollectRockstarGames(rsgDoc.RootElement, rsgGames);
            check(rsgGames.Count == 1 && rsgGames["rdr2"].Title == "Red Dead Redemption 2" && rsgGames["rdr2"].PlaytimeSeconds == 7200,
                "Rockstar parser must filter out console-only entries and normalize PC titles and playtime.");
        }

        // 3. End-to-end capture & encrypted persistence into real SQLite LibraryStore
        var dbPath = Path.Combine(root, "capture-store.db");
        var store = new LibraryStore(dbPath);
        await store.InitializeAsync().ConfigureAwait(false);
        var protector = new InMemoryTestSecretProtector();

        // Steam Web + Steam Chat capture
        const string steamId = "76561198012345678";
        const string steamToken = "eyAidHlwIjogIkpXVCIsICJhbGciOiAiRWREU0EiIH0.syntheticSteamWebApiToken123456";
        var steamSession = new FakeCefWebSession("storefront-steam", "https://store.steampowered.com/")
        {
            EvalResult = JsonSerializer.Serialize(new
            {
                userInfo = JsonSerializer.Serialize(new { logged_in = true, steamid = steamId, account_name = "GabeLinux" }),
                storeConfig = JsonSerializer.Serialize(new { webapi_token = steamToken })
            })
        };
        steamSession.Cookies.Add(new CefCookie("steamLoginSecure", $"{steamId}%7C%7C{steamToken}", "steamcommunity.com", "/", Secure: true, HttpOnly: true, ExpiresUtc: DateTimeOffset.UtcNow.AddDays(7)));
        steamSession.Cookies.Add(new CefCookie("sessionid", "abcdef123456", "steamcommunity.com", "/", Secure: true, HttpOnly: false, ExpiresUtc: null));

        using var capture = new CefStorefrontWebCapture(store, protector, cookies => new HttpClient(new StorefrontMockHttpHandler(cookies)));
        var capturedSteam = await capture.CaptureSteamWebSessionAsync(steamSession).ConfigureAwait(false);
        check(capturedSteam.AccountId == steamId && capturedSteam.AchievementsAvailable,
            "CaptureSteamWebSessionAsync must extract SteamID64, token, and HttpOnly steamLoginSecure cookie.");
        check(await CefStorefrontWebCapture.IsSteamChatAuthenticatedAsync(steamSession).ConfigureAwait(false),
            "IsSteamChatAuthenticatedAsync must detect authenticated Steam Community session.");
        var savedSteamPref = await store.GetPreferenceAsync(CoreSteamCredentialStore.WebSessionPreferenceKey).ConfigureAwait(false);
        check(!string.IsNullOrWhiteSpace(savedSteamPref) && !savedSteamPref.Contains(steamToken, StringComparison.Ordinal),
            "Steam web session must be stored encrypted in LibraryStore under steam.webSession.protected.");
        var steamCreds = new CoreSteamCredentialStore(store, protector);
        check((await steamCreds.GetWebSessionAsync().ConfigureAwait(false))?.AccountId == steamId,
            "CoreSteamCredentialStore must decrypt the CEF-captured Steam web session.");

        // Battle.net full end-to-end capture + cookie rotation back into CEF + LibraryStore import
        var bnetSession = new FakeCefWebSession("storefront-battlenet", "https://account.battle.net/");
        bnetSession.Cookies.Add(new CefCookie("SESSION", "initial-http-only-session", "account.battle.net", "/", Secure: true, HttpOnly: true, ExpiresUtc: DateTimeOffset.UtcNow.AddHours(2)));
        var bnetReport = await capture.CaptureAndImportStorefrontAsync("BattleNet", bnetSession, interactive: true).ConfigureAwait(false);
        check(bnetReport.Added == 1, $"BattleNet CEF capture must import owned games into LibraryStore (added: {bnetReport.Added}).");
        check(bnetSession.Cookies.Any(c => c.Name == "SESSION" && c.Value == "rotated-bnet-session"),
            "Rotated Battle.net HttpOnly cookies must be written back to the CEF session.");
        var savedBnet = await capture.GetSavedBattleNetSessionAsync().ConfigureAwait(false);
        check(savedBnet is { AccountId: "bnet-acc-99" } && savedBnet.Cookies.Any(c => c.Name == "SESSION"),
            "Encrypted Battle.net cookies must persist under battlenet.webSession.protected.v1.");
        var savedMeta = await capture.GetStorefrontSessionMetadataAsync("BattleNet").ConfigureAwait(false);
        check(savedMeta is { Provider: "BattleNet", ProfileId: "storefront-battlenet", AccountId: "bnet-acc-99" },
            "Storefront session metadata must persist encrypted under storefront.battlenet.session.protected.v1.");
        var allGames = await store.GetGamesAsync("Diablo IV", "all", LibraryStore.AllCollectionsId).ConfigureAwait(false);
        check(allGames.Count == 1 && allGames[0].SourceCopies.Any(c => c.Store == "BattleNet" && c.ExternalId == "bnet:Fen"),
            "Imported Battle.net game must use exact Windows Store='BattleNet' and ExternalId='bnet:Fen'.");

        // EA end-to-end capture & encrypted session persistence
        var eaSession = new FakeCefWebSession("storefront-ea", "https://www.ea.com/");
        eaSession.Cookies.Add(new CefCookie("remid", "ea-remid-cookie", ".ea.com", "/connect", Secure: true, HttpOnly: true, ExpiresUtc: DateTimeOffset.UtcNow.AddDays(30)));
        var eaReport = await capture.CaptureAndImportStorefrontAsync("EA", eaSession, interactive: true).ConfigureAwait(false);
        check(eaReport.Added == 1 && (await capture.GetSavedEaSessionAsync().ConfigureAwait(false))?.AccountId == "ea-acc-77",
            "EA CEF capture must import owned games and persist encrypted session under ea.webSession.protected.v1.");

        // Ubisoft end-to-end capture & encrypted session persistence
        var ubiCefSession = new FakeCefWebSession("storefront-ubisoft", "https://connect.ubisoft.com/ready")
        {
            EvalResult = ubiStorage
        };
        var ubiReport = await capture.CaptureAndImportStorefrontAsync("Ubisoft", ubiCefSession, interactive: true).ConfigureAwait(false);
        check(ubiReport.Added == 1 && (await capture.GetSavedUbisoftSessionAsync().ConfigureAwait(false))?.UserId == "ubi-user-7",
            "Ubisoft CEF capture must import PC games and persist encrypted session under ubisoft.webSession.protected.v1.");

        // Rockstar end-to-end capture & encrypted session persistence
        var rsgCefSession = new FakeCefWebSession("storefront-rockstar", "https://www.rockstargames.com/");
        rsgCefSession.Cookies.Add(new CefCookie("BearerToken", fakeJwt, ".rockstargames.com", "/", Secure: true, HttpOnly: true, ExpiresUtc: DateTimeOffset.UtcNow.AddHours(1)));
        var rsgReport = await capture.CaptureAndImportStorefrontAsync("Rockstar", rsgCefSession, interactive: true).ConfigureAwait(false);
        check(rsgReport.Added == 1 && (await capture.GetSavedRockstarSessionAsync().ConfigureAwait(false))?.AccountId == "rsg-42",
            "Rockstar CEF capture must import PC games and persist encrypted session under rockstar.webSession.protected.v1.");
    }

    private static byte[] BuildSyntheticTarGz((string Path, byte[] Content)[] files)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gz))
        {
            foreach (var (path, content) in files)
            {
                using var contentStream = new MemoryStream(content);
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, path) { DataStream = contentStream });
            }
        }
        return ms.ToArray();
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private sealed class StaticBytesHttpHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
    }

    private sealed class StorefrontMockHttpHandler(CookieContainer? cookies) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? "";
            if (url == CefStorefrontWebCapture.BattleNetStatusUrl)
            {
                cookies?.Add(new Uri("https://account.battle.net/"), new Cookie("SESSION", "rotated-bnet-session", "/", "account.battle.net") { Secure = true, HttpOnly = true });
                return Json("""{"authenticated":true,"accountId":"bnet-acc-99","battleTag":"DeckUser#2026"}""");
            }
            if (url == CefStorefrontWebCapture.BattleNetGamesUrl)
                return Json("""{"gameAccounts":[{"titleId":4613486,"localizedGameName":"Diablo IV","gameAccountStatus":"ACTIVE"}]}""");
            if (url == CefStorefrontWebCapture.BattleNetClassicGamesUrl)
                return Json("""{"classicGames":[]}""");
            if (url == CefStorefrontWebCapture.EaTokenUrl)
                return Json("""{"access_token":"ea-access-token-123456","expires_in":3600}""");
            if (url == CefStorefrontWebCapture.EaGraphQlUrl)
            {
                var body = request.Content is not null ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false) : "";
                if (body.Contains("GetUserPlayer", StringComparison.Ordinal))
                    return Json("""{"data":{"me":{"pd":"ea-acc-77","player":{"pd":"ea-acc-77","displayName":"CommanderShepard"}}}}""");
                if (body.Contains("getOwnedGames", StringComparison.Ordinal))
                    return Json("""{"data":{"me":{"pd":"ea-acc-77","ownedGameProducts":{"next":"","totalCount":1,"items":[{"originOfferId":"OFR.100","product":{"name":"Dead Space","gameSlug":"dead-space","baseItem":{"title":"Dead Space","baseGameSlug":"dead-space","gameType":"BASE_GAME"},"gameProductUser":{"status":"ACTIVE","ownershipMethods":["DIRECT_PURCHASE"]}}}]}}}}""");
                return Json("""{"data":{"me":{"recentGames":{"items":[{"gameSlug":"dead-space","totalPlayTimeSeconds":3600}]}}}}""");
            }
            if (url == CefStorefrontWebCapture.UbisoftGraphQlUrl)
                return Json("""{"data":{"viewer":{"id":"ubi-user-7","ownedGames":{"totalCount":1,"nodes":[{"id":"1","spaceId":"space-rayman","name":"Rayman Legends","viewer":{"meta":{"ownedPlatformGroups":[{"type":"PC"}]}}}]}}}}""");
            if (url == CefStorefrontWebCapture.RockstarUserJsonUrl)
                return Json("""{"logged_in":true,"rockstarId":"rsg-42","nickname":"ArthurMorgan","gamesOwned":[{"name":"gta5","platform":"pc","playtimeMinutes":90}]}""");
            if (url.StartsWith("https://scapi.rockstargames.com/", StringComparison.Ordinal))
                return Json("""{"status":true,"accounts":[]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
    }

    internal sealed class InMemoryTestSecretProtector : ISecretProtector
    {
        private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

        public Task<byte[]> ProtectAsync(ReadOnlyMemory<byte> plaintext, string scope, CancellationToken ct = default)
        {
            var scoped = HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 32, "test"u8.ToArray(), Encoding.UTF8.GetBytes(scope));
            var result = new byte[12 + 16 + plaintext.Length];
            var nonce = result.AsSpan(0, 12);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(scoped, 16);
            aes.Encrypt(nonce, plaintext.Span, result.AsSpan(28), result.AsSpan(12, 16));
            return Task.FromResult(result);
        }

        public Task<byte[]> UnprotectAsync(ReadOnlyMemory<byte> ciphertext, string scope, CancellationToken ct = default)
        {
            var scoped = HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 32, "test"u8.ToArray(), Encoding.UTF8.GetBytes(scope));
            var plain = new byte[ciphertext.Length - 28];
            using var aes = new AesGcm(scoped, 16);
            aes.Decrypt(ciphertext.Span[..12], ciphertext.Span[28..], ciphertext.Span.Slice(12, 16), plain);
            return Task.FromResult(plain);
        }
    }

    private sealed class FakeCefWebSession(string profileKey, string initialUrl) : ICefWebSession
    {
        public string SessionId { get; } = Guid.NewGuid().ToString("N");
        public string ProfileKey { get; } = profileKey;
        public string CurrentUrl { get; private set; } = initialUrl;
        public string Title => "Test";
        public bool IsLoading => false;
        public bool CanGoBack => false;
        public bool CanGoForward => false;
        public int Width { get; private set; } = 1280;
        public int Height { get; private set; } = 800;
        public float DeviceScaleFactor { get; private set; } = 1.0f;
        public bool IsDisposed { get; private set; }

        public string? EvalResult { get; set; }
        public List<CefCookie> Cookies { get; } = [];

        public event EventHandler<CefFrameUpdatedEventArgs>? FrameUpdated { add { } remove { } }
        public event EventHandler<CefNavigationStateChangedEventArgs>? NavigationStateChanged { add { } remove { } }
        public event EventHandler<CefPopupRequestedEventArgs>? PopupRequested { add { } remove { } }
        public event EventHandler<CefDownloadRequestedEventArgs>? DownloadRequested { add { } remove { } }
        public event EventHandler<CefConsoleMessageEventArgs>? ConsoleMessageReceived { add { } remove { } }

        public void Navigate(string url) => CurrentUrl = url;
        public void Navigate(Uri uri) => CurrentUrl = uri.AbsoluteUri;
        public Task<bool> NavigateAndWaitAsync(Uri uri, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            CurrentUrl = uri.AbsoluteUri;
            return Task.FromResult(true);
        }
        public void GoBack() { }
        public void GoForward() { }
        public void Reload(bool ignoreCache = false) { }
        public void Stop() { }
        public void Resize(int width, int height, float deviceScaleFactor = 1.0f) { Width = width; Height = height; DeviceScaleFactor = deviceScaleFactor; }
        public void SetHidden(bool hidden) { }
        public void Invalidate() { }
        public bool TryCopyLatestFrame(Span<byte> destination, out int width, out int height) { width = 0; height = 0; return false; }
        public void SendMouseMove(int x, int y, bool mouseLeave = false, CefInputModifiers modifiers = CefInputModifiers.None) { }
        public void SendMouseButton(int x, int y, CefMouseButton button, bool isUp, int clickCount = 1, CefInputModifiers modifiers = CefInputModifiers.None) { }
        public void SendMouseWheel(int x, int y, int deltaX, int deltaY, CefInputModifiers modifiers = CefInputModifiers.None) { }
        public void SendKey(CefKeyAction action, int windowsKeyCode, int nativeKeyCode, char character = '\0', CefInputModifiers modifiers = CefInputModifiers.None, bool isSystemKey = false) { }
        public void SendChar(char character, CefInputModifiers modifiers = CefInputModifiers.None) { }
        public void CommitText(string text) { }
        public void SetFocus(bool focused) { }
        public void Copy() { }
        public void Paste() { }
        public void SelectAll() { }
        public void Cut() { }
        public void Undo() { }
        public void Redo() { }

        public Task ExecuteJavaScriptAsync(string script, string? scriptUrl = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task<string?> EvaluateJavaScriptAsync(string expression, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult(EvalResult);
        public Task<IReadOnlyList<CefCookie>> GetCookiesAsync(string? url = null, bool includeHttpOnly = true, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CefCookie>>(Cookies.Where(c => includeHttpOnly || !c.HttpOnly).ToArray());

        public Task<bool> SetCookieAsync(string url, CefCookie cookie, CancellationToken ct = default)
        {
            Cookies.RemoveAll(c => string.Equals(c.Name, cookie.Name, StringComparison.Ordinal)
                && string.Equals(c.Domain, cookie.Domain, StringComparison.OrdinalIgnoreCase)
                && string.Equals(c.Path, cookie.Path, StringComparison.Ordinal));
            Cookies.Add(cookie);
            return Task.FromResult(true);
        }

        public Task<int> ClearCookiesAsync(string? url = null, string? cookieName = null, CancellationToken ct = default)
        {
            var removed = Cookies.RemoveAll(c => cookieName is null || c.Name == cookieName);
            return Task.FromResult(removed);
        }

        public ValueTask DisposeAsync() { IsDisposed = true; return ValueTask.CompletedTask; }
    }
}
