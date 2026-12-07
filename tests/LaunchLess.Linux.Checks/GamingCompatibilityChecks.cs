using System.Runtime.Versioning;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services.SaveGames.Cloud;
using LaunchLess.Platform.Linux;

namespace LaunchLess.Linux.Checks;

[SupportedOSPlatform("linux")]
internal static class GamingCompatibilityChecks
{
    public static void Run(string root, XdgPlatformPaths paths, Action<bool, string> check)
    {
        // 1. UMU GAMEID & STORE resolution
        var epicCopy = new GameCopy(1, 1, "Epic", "fn-123", "", "", "", 0, null, StableId: "stable-epic");
        var (epicStore, epicGameId) = LinuxGameCompatibility.ResolveUmuMetadata(epicCopy);
        check(epicStore == "egs" && epicGameId == "fn-123", "UMU metadata must map Epic to STORE=egs and GAMEID=externalId.");

        var gogCopy = new GameCopy(2, 2, "GOG", "1207658924", "", "", "", 0, null, StableId: "stable-gog");
        var (gogStore, gogGameId) = LinuxGameCompatibility.ResolveUmuMetadata(gogCopy);
        check(gogStore == "gog" && gogGameId == "1207658924", "UMU metadata must map GOG to STORE=gog.");

        // 2. WinePrefixManager Windows save path mapping
        var prefix = Directory.CreateDirectory(Path.Combine(root, "wine-pfx")).FullName;
        var driveC = Directory.CreateDirectory(Path.Combine(prefix, "pfx", "drive_c", "users", "steamuser")).FullName;
        var mappedAppData = WinePrefixManager.ResolveWindowsSavePathInPrefix(prefix, @"%APPDATA%\HollowKnight\Saves");
        check(mappedAppData == Path.Combine(driveC, "AppData", "Roaming", "HollowKnight", "Saves"),
            "WinePrefixManager must map %APPDATA% into pfx/drive_c/users/steamuser/AppData/Roaming.");
        var mappedLocal = WinePrefixManager.ResolveWindowsSavePathInPrefix(prefix, @"C:\Users\alice\AppData\Local\MyGame");
        check(mappedLocal == Path.Combine(driveC, "AppData", "Local", "MyGame"),
            "WinePrefixManager must remap Windows user profile paths into steamuser.");
        check(WinePrefixManager.ResolveWindowsSavePathInPrefix(prefix, @"%APPDATA%\..\..\outside") is null,
            "WinePrefixManager must reject path traversal in Windows save templates.");

        // 3. GOG cloud save --os linux vs windows
        var linuxArgs = GogdlCloudSaveBackend.BuildSyncArguments("1234", "/tmp/saves", 0, null, CloudSaveResolution.KeepLocalUpload, "linux");
        check(linuxArgs.Contains("--os") && linuxArgs.Contains("linux"), "GogdlCloudSaveBackend must pass --os linux for native GOG builds.");

        // 4. ProtonReleaseInstaller managed delete & traversal rejection
        var protonRoot = Path.Combine(root, "proton-data");
        var managedDir = Directory.CreateDirectory(Path.Combine(protonRoot, "Runtimes", "Proton", "GE-Proton9-20")).FullName;
        File.WriteAllText(Path.Combine(managedDir, "proton"), "#!/bin/sh\n");
        var installer = new ProtonReleaseInstaller(protonRoot);
        var traversalBlocked = false;
        try { installer.DeleteManagedInstallation("../outside"); }
        catch (ArgumentException) { traversalBlocked = true; }
        check(traversalBlocked, "ProtonReleaseInstaller must reject path traversal on delete.");
        check(installer.DeleteManagedInstallation("GE-Proton9-20") && !Directory.Exists(managedDir),
            "ProtonReleaseInstaller must delete managed GE-Proton directories cleanly.");

        // 5. LinuxDesktopEntryScanner
        var appsDir = Directory.CreateDirectory(Path.Combine(root, "desktop-apps")).FullName;
        File.WriteAllText(Path.Combine(appsDir, "celeste.desktop"), """
            [Desktop Entry]
            Type=Application
            Name=Celeste
            Exec=env FOO=1 /usr/bin/celeste --fullscreen %u
            Categories=Game;ActionGame;
            """);
        File.WriteAllText(Path.Combine(appsDir, "editor.desktop"), """
            [Desktop Entry]
            Type=Application
            Name=Text Editor
            Exec=/usr/bin/gedit
            Categories=Utility;
            """);
        var desktopGames = LinuxDesktopEntryScanner.Scan(paths, [appsDir]);
        check(desktopGames.Count == 1 && desktopGames[0].Name == "Celeste" && desktopGames[0].Executable == "/usr/bin/celeste" && desktopGames[0].Arguments == "--fullscreen",
            "LinuxDesktopEntryScanner must detect Game desktop entries and strip env/field codes.");

        // 6. LinuxWineStoreScanner (EA / Ubisoft / Battle.net / Rockstar prefixes)
        var eaGameDir = Directory.CreateDirectory(Path.Combine(prefix, "pfx", "drive_c", "Program Files", "EA Games", "Mass Effect")).FullName;
        var eaExe = Path.Combine(eaGameDir, "MassEffect.exe");
        File.WriteAllBytes(eaExe, new byte[64]);
        var wineGames = LinuxWineStoreScanner.DiscoverInPrefixes([prefix]);
        check(wineGames.Count == 1 && wineGames[0].Store == "EA" && wineGames[0].Title == "Mass Effect" && wineGames[0].WinePrefixPath == prefix,
            "LinuxWineStoreScanner must detect EA/Ubisoft/Battle.net/Rockstar games inside Wine/Proton prefixes.");

        // 7. Flatpak ROM sandbox permission parser & RetroDECK preset
        check(LinuxEmulatorDiscovery.BuiltInPresetsForAudit.Any(p => p.PresetKey == "retrodeck"),
            "LinuxEmulatorDiscovery must include RetroDECK preset.");
        check(LinuxEmulatorDiscovery.HasFlatpakFilesystemAccess("[Context]\nfilesystems=home;xdg-download;", Path.Combine(paths.HomeDirectory, "ROMs"), paths.HomeDirectory),
            "Flatpak ROM permission check must allow paths inside home when 'home' is granted.");
        check(!LinuxEmulatorDiscovery.HasFlatpakFilesystemAccess("[Context]\nfilesystems=xdg-documents;", "/mnt/external/ROMs", paths.HomeDirectory),
            "Flatpak ROM permission check must warn when external mount is not exposed to sandbox.");

        // 8. Loopback Steam OpenID URI & callback parser, YouTube URL validator, Gamepad glyph classifier, CLI flags
        var openIdUri = LinuxLoopbackOAuthListener.BuildSteamOpenIdUri(new Uri("http://127.0.0.1:45123/steam/callback"));
        check(openIdUri.Host == "steamcommunity.com" && openIdUri.Query.Contains("openid.mode=checkid_setup", StringComparison.Ordinal),
            "Steam OpenID URI builder must target steamcommunity.com.");
        var steamId = LinuxLoopbackOAuthListener.TryParseSteamIdFromOpenIdCallback(
            new Uri("http://127.0.0.1:45123/steam/callback?openid.claimed_id=https%3A%2F%2Fsteamcommunity.com%2Fopenid%2Fid%2F76561198000000001"));
        check(steamId == "76561198000000001", "Steam OpenID callback parser must extract 64-bit SteamID.");

        check(LinuxYouTubeStreamResolver.IsAllowedYouTubeUrl("dQw4w9WgXcQ", out var ytUri) && ytUri?.Host == "www.youtube.com",
            "YouTube resolver must accept 11-character IDs.");
        check(!LinuxYouTubeStreamResolver.IsAllowedYouTubeUrl("https://evil.example/watch?v=123", out _),
            "YouTube resolver must reject non-YouTube domains.");

        check(SdlGamepadNavigation.ClassifyGlyphFamily(6, "DualSense Wireless Controller") == GamepadGlyphFamily.PlayStation,
            "Gamepad glyph classifier must detect DualSense as PlayStation.");
        check(SdlGamepadNavigation.ClassifyGlyphFamily(1, "Steam Deck") == GamepadGlyphFamily.SteamDeck,
            "Gamepad glyph classifier must detect Steam Deck.");
        check(SdlGamepadNavigation.ClassifyGlyphFamily(7, null) == GamepadGlyphFamily.Nintendo,
            "Gamepad glyph classifier must detect Switch Pro as Nintendo.");

        var cli = LinuxActivationRequest.FromArguments(["--gamescope", "--safe-mode", "--portable", "--minimized"]);
        check(cli is { ConsoleMode: true, Gamescope: true, SafeMode: true, Portable: true, Minimized: true },
            "CLI activation parser must support --gamescope, --safe-mode, --portable, and --minimized.");
    }
}
