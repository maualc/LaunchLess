using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using LaunchLess.Desktop.Models;
using LaunchLess.Desktop.Services;
using LaunchLess.Platform.Linux;

namespace LaunchLess.Linux.Checks;

internal static class Block4PlatformChecks
{
    public static void RunPortable(string root, Action<bool, string> check)
    {
        var block4Root = Directory.CreateDirectory(Path.Combine(root, "block4-portable")).FullName;
        CheckStatusNotifierTrayMenu(check);
        CheckExternalGameDetector(block4Root, check);
        CheckTelemetryBatteryAndHud(block4Root, check);
        Console.WriteLine("PASS: Block 4 portable checks (StatusNotifier DBusMenu layout/localization/dispatch, external game detector via synthetic /proc, system battery & HUD formatting).");
    }

    [SupportedOSPlatform("linux")]
    public static void RunLinux(string root, Action<bool, string> check)
    {
        _ = root;
        CheckOverlayClickThroughGuard(check);
        Console.WriteLine("PASS: Block 4 Linux checks (X11 click-through guard).");
    }

#pragma warning disable CA1416 // Pure managed tray menu model/dispatch tests do not invoke Linux syscalls or D-Bus.
    private static void CheckStatusNotifierTrayMenu(Action<bool, string> check)
    {
        var previousLanguage = LocalizationService.CurrentCode;
        try
        {
            var tray = new LinuxStatusNotifierTray();

            // English labels without recent games
            LocalizationService.SetLanguage("en-US");
            var enEntries = tray.BuildMenuEntries();
            check(enEntries.Select(item => item.Id).SequenceEqual([1, 2, 20, 21, 22]),
                "Tray menu without recent games must emit IDs [1, 2, 20, 21, 22].");
            check(enEntries[0] is { Id: 1, Label: "Open LaunchLess", IsSeparator: false }
                && enEntries[1] is { Id: 2, Label: "Open Console Mode", IsSeparator: false }
                && enEntries[2] is { Id: 20, IsSeparator: true }
                && enEntries[3] is { Id: 21, Label: "Check for updates", IsSeparator: false }
                && enEntries[4] is { Id: 22, Label: "Quit LaunchLess", IsSeparator: false },
                "Tray menu must use expected English labels and separator.");

            // Spanish labels
            LocalizationService.SetLanguage("es-ES");
            var esEntries = tray.BuildMenuEntries();
            check(esEntries[0].Label == "Abrir LaunchLess"
                && esEntries[1].Label == "Abrir modo Consola"
                && esEntries[3].Label == "Buscar actualizaciones"
                && esEntries[4].Label == "Salir de LaunchLess",
                "Tray menu must switch labels to Spanish when LocalizationService is es-ES.");

            // Recent games: deduplicates, skips blank titles, caps at 5, adds separator id=3 and items id=10..14
            tray.UpdateRecentGames([
                new TrayRecentGame(101, "  Hades  "),
                new TrayRecentGame(101, "Hades Duplicate"),
                new TrayRecentGame(102, ""),
                new TrayRecentGame(103, "Celeste"),
                new TrayRecentGame(104, "Hollow Knight"),
                new TrayRecentGame(105, "Balatro"),
                new TrayRecentGame(106, "Slay the Spire"),
                new TrayRecentGame(107, "Sixth Game Over Cap")
            ]);

            var withRecent = tray.BuildMenuEntries();
            check(withRecent.Select(item => item.Id).SequenceEqual([1, 2, 3, 10, 11, 12, 13, 14, 20, 21, 22]),
                "Tray menu with recent games must include separator 3 and up to 5 recent items (10..14).");
            check(withRecent[3] is { Id: 10, Label: "Hades", GameId: 101, IsSeparator: false }
                && withRecent[4] is { Id: 11, Label: "Celeste", GameId: 103 }
                && withRecent[7] is { Id: 14, Label: "Slay the Spire", GameId: 106 },
                "Recent games in tray menu must trim titles, deduplicate IDs, skip blank entries, and cap at 5.");

            // Click dispatch
            var activated = 0;
            var consoleOpened = 0;
            var updatesChecked = 0;
            var quitCount = 0;
            var launchedGames = new List<long>();
            tray.ActivateRequested += () => activated++;
            tray.ConsoleModeRequested += () => consoleOpened++;
            tray.CheckUpdatesRequested += () => updatesChecked++;
            tray.QuitRequested += () => quitCount++;
            tray.RecentGameLaunchRequested += gameId => launchedGames.Add(gameId);

            check(tray.InvokeMenuItem(1) && activated == 1, "Menu item 1 must trigger ActivateRequested.");
            check(tray.InvokeMenuItem(2) && consoleOpened == 1, "Menu item 2 must trigger ConsoleModeRequested.");
            check(tray.InvokeMenuItem(10) && tray.InvokeMenuItem(12) && launchedGames.SequenceEqual([101L, 104L]),
                "Menu items 10..14 must trigger RecentGameLaunchRequested with matching GameId.");
            check(tray.InvokeMenuItem(21) && updatesChecked == 1, "Menu item 21 must trigger CheckUpdatesRequested.");
            check(tray.InvokeMenuItem(22) && quitCount == 1, "Menu item 22 must trigger QuitRequested.");
            check(!tray.InvokeMenuItem(3) && !tray.InvokeMenuItem(20) && !tray.InvokeMenuItem(99),
                "Separators and unknown IDs must return false without raising events.");
        }
        finally
        {
            LocalizationService.SetLanguage(previousLanguage);
        }
    }
#pragma warning restore CA1416

    [SupportedOSPlatform("linux")]
    private static void CheckOverlayClickThroughGuard(Action<bool, string> check)
    {
        check(!LinuxGameOverlayHost.TryApplyX11ClickThrough(nint.Zero),
            "TryApplyX11ClickThrough must return false cleanly for a zero window handle.");
    }

    private static void CheckExternalGameDetector(string root, Action<bool, string> check)
    {
        var procRoot = Directory.CreateDirectory(Path.Combine(root, "mock-proc")).FullName;

        var hadesCopy = new GameCopy(
            Id: 501,
            GameId: 11,
            Store: "Steam",
            ExternalId: "1145360",
            LaunchTarget: "steam://rungameid/1145360",
            Arguments: "",
            WorkingDirectory: "",
            PlaytimeSeconds: 0,
            LastPlayedAtUtc: null,
            InstallState: "Installed");
        var hadesGame = new Game(
            Id: 11,
            Title: "Hades",
            Platform: "Steam",
            ExecutablePath: "",
            Arguments: "",
            WorkingDirectory: "",
            CoverPath: null,
            Tags: "",
            IsFavorite: false,
            IsHidden: false,
            PlaytimeSeconds: 0,
            LastPlayedAtUtc: null,
            Collections: "",
            AvailableCopies: [hadesCopy]);

        var celesteCopy = new GameCopy(
            Id: 502,
            GameId: 12,
            Store: "GOG",
            ExternalId: "gog-celeste",
            LaunchTarget: "/games/Celeste/Celeste.exe",
            Arguments: "",
            WorkingDirectory: "/games/Celeste",
            PlaytimeSeconds: 0,
            LastPlayedAtUtc: null,
            InstallState: "Installed");
        var celesteGame = new Game(
            Id: 12,
            Title: "Celeste",
            Platform: "GOG",
            ExecutablePath: "/games/Celeste/Celeste.exe",
            Arguments: "",
            WorkingDirectory: "/games/Celeste",
            CoverPath: null,
            Tags: "",
            IsFavorite: false,
            IsHidden: false,
            PlaytimeSeconds: 0,
            LastPlayedAtUtc: null,
            Collections: "",
            AvailableCopies: [celesteCopy]);

        var library = new[] { hadesGame, celesteGame };

        // 2001: Library match by SteamAppId env var
        WriteMockProc(procRoot, 2001, comm: "Hades.x86_64", state: 'S', startTime: 41001,
            cmdline: "/opt/custom/Hades.x86_64 --vulkan",
            environ: ["HOME=/home/tester", "SteamAppId=1145360"]);

        // 2002: Library match by Proton/Wine command line referencing install dir
        WriteMockProc(procRoot, 2002, comm: "Celeste.exe", state: 'R', startTime: 41002,
            cmdline: @"Z:\games\Celeste\Celeste.exe --fullscreen");

        // 2003: Duplicate wrapper for Celeste (should deduplicate in favor of 2002)
        WriteMockProc(procRoot, 2003, comm: "wine64-preloader", state: 'S', startTime: 41003,
            cmdline: "/games/Celeste/start.sh");

        // 2004: Ignored browser process
        WriteMockProc(procRoot, 2004, comm: "firefox", state: 'S', startTime: 41004,
            cmdline: "/usr/lib/firefox/firefox",
            environ: ["SteamAppId=1145360"]);

        // 2005: Ignored crash handler substring
        WriteMockProc(procRoot, 2005, comm: "crashpad_handler", state: 'S', startTime: 41005,
            cmdline: "/games/Celeste/crashpad_handler");

        // 2006: Excluded Proton path
        WriteMockProc(procRoot, 2006, comm: "proton", state: 'S', startTime: 41006,
            cmdline: "/home/tester/.local/share/Steam/steamapps/common/Proton - Experimental/proton run");

        // 2007: Excluded Lutris runner path
        WriteMockProc(procRoot, 2007, comm: "runner-bin", state: 'S', startTime: 41007,
            cmdline: "/home/tester/.local/share/lutris/runners/wine/lutris-ge/bin/runner-bin");

        // 2008: Known game install path not in library
        WriteMockProc(procRoot, 2008, comm: "hollow_knight", state: 'S', startTime: 41008,
            cmdline: "/home/tester/.local/share/Steam/steamapps/common/Hollow Knight/hollow_knight.x86_64");

        // 2009: Zombie process (must be skipped)
        WriteMockProc(procRoot, 2009, comm: "DeadGame", state: 'Z', startTime: 41009,
            cmdline: "/home/tester/.local/share/Steam/steamapps/common/DeadGame/game.x86_64");

        var matches = LinuxExternalGameDetector.DetectRunningGames(library, procRoot);
        check(matches.Count == 3,
            $"External game detector must return 3 deduplicated active games (got {matches.Count}: {string.Join(", ", matches.Select(m => $"{m.Pid}:{m.Title}"))}).");

        var hadesMatch = matches.SingleOrDefault(m => m.GameId == 11);
        check(hadesMatch is { Pid: 2001, StartTime: 41001, Title: "Hades", GameCopyId: 501, SteamAppId: "1145360", MatchedReason: "SteamAppId" },
            "External game detector must match Steam library games by SteamAppId environment variable.");

        var celesteMatch = matches.SingleOrDefault(m => m.GameId == 12);
        check(celesteMatch is { Pid: 2002, StartTime: 41002, Title: "Celeste", GameCopyId: 502 },
            "External game detector must match library paths via Proton/Wine cmdline and prefer non-wrapper executable when deduplicating.");

        var knownMatch = matches.SingleOrDefault(m => m.GameId is null);
        check(knownMatch is { Pid: 2008, Title: "Hollow Knight", MatchedReason: "KnownGamePath" },
            "External game detector must match non-library games in known Linux install paths.");

        // IsMatchAlive verification
        check(LinuxExternalGameDetector.IsMatchAlive(hadesMatch!, procRoot),
            "IsMatchAlive must return true while PID and StartTime match a non-zombie process.");
        check(!LinuxExternalGameDetector.IsMatchAlive(hadesMatch! with { StartTime = 99999 }, procRoot),
            "IsMatchAlive must return false if StartTime changed (PID reuse protection).");
        check(!LinuxExternalGameDetector.IsMatchAlive(new LinuxExternalGameMatch(2009, 41009, "DeadGame", null, null, null, null, "KnownGamePath"), procRoot),
            "IsMatchAlive must return false for zombie processes.");
        check(!LinuxExternalGameDetector.IsMatchAlive(new LinuxExternalGameMatch(99999, 1, "Missing", null, null, null, null, "KnownGamePath"), procRoot),
            "IsMatchAlive must return false for missing PIDs.");
    }

    private static void CheckTelemetryBatteryAndHud(string root, Action<bool, string> check)
    {
        var powerRoot = Directory.CreateDirectory(Path.Combine(root, "power_supply")).FullName;
        var bat0 = Directory.CreateDirectory(Path.Combine(powerRoot, "BAT0")).FullName;
        File.WriteAllText(Path.Combine(bat0, "capacity"), "78\n");
        File.WriteAllText(Path.Combine(bat0, "status"), "Charging\n");

        var (pct0, charging0) = LinuxPerformanceTelemetry.ReadSystemBattery(powerRoot);
        check(pct0 == 78 && charging0 == true,
            "ReadSystemBattery must read capacity and Charging status from BAT* directories.");

        var dischargingRoot = Directory.CreateDirectory(Path.Combine(root, "power_supply_discharging")).FullName;
        var batteryDir = Directory.CreateDirectory(Path.Combine(dischargingRoot, "battery")).FullName;
        File.WriteAllText(Path.Combine(batteryDir, "capacity"), "42\n");
        File.WriteAllText(Path.Combine(batteryDir, "status"), "Discharging\n");

        var (pct1, charging1) = LinuxPerformanceTelemetry.ReadSystemBattery(dischargingRoot);
        check(pct1 == 42 && charging1 == false,
            "ReadSystemBattery must support lowercase battery* directories and Discharging status.");

        var (missingPct, missingCharging) = LinuxPerformanceTelemetry.ReadSystemBattery(Path.Combine(root, "nonexistent-power"));
        check(missingPct is null && missingCharging is null,
            "ReadSystemBattery must return (null, null) when power_supply directory does not exist.");

        var data = new LinuxPerformanceData(
            CpuPercent: 34.6,
            GpuPercent: 61.2,
            UsedMemoryGiB: 8.4,
            TotalMemoryGiB: 16.0,
            CpuTempC: 67.4,
            GpuTempC: 59.8,
            BatteryPercent: 78,
            IsCharging: true);

        var compact = data.FormatCompactHudLine(TimeSpan.FromMinutes(12) + TimeSpan.FromSeconds(5), controllerBattery: 85);
        check(compact == "12:05 · CPU 35% · GPU 61% · RAM 8.4/16.0 GiB · BAT 78%+ · PAD 85%",
            $"FormatCompactHudLine produced unexpected output: {compact}");

        var compactLong = data.FormatCompactHudLine(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(3));
        check(compactLong.StartsWith("1:02:03 · ", StringComparison.Ordinal) && !compactLong.Contains("PAD", StringComparison.Ordinal),
            $"FormatCompactHudLine must format >= 1h elapsed as H:MM:SS and omit PAD when absent: {compactLong}");

        var secondary = data.FormatFullHudSecondaryLine(controllerBattery: 85);
        check(secondary == "CPU 67°C · GPU 60°C · BAT 78% (Charging) · PAD 85%",
            $"FormatFullHudSecondaryLine produced unexpected output: {secondary}");

        var emptyData = new LinuxPerformanceData(null, null, null, null);
        check(emptyData.FormatFullHudSecondaryLine() == string.Empty,
            "FormatFullHudSecondaryLine must return empty string when no secondary metrics are present.");
    }

    private static void WriteMockProc(
        string procRoot,
        int pid,
        string comm,
        char state,
        ulong startTime,
        string? cmdline = null,
        IReadOnlyList<string>? environ = null)
    {
        var pidDir = Directory.CreateDirectory(Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture))).FullName;
        // Format expected by LinuxProcfs.ParseProcStat:
        // pid (comm) state ppid pgrp session tty_nr tpgid flags minflt cminflt majflt cmajflt utime stime cutime cstime priority nice num_threads itrealvalue starttime vsize rss
        var stat = $"{pid} ({comm}) {state} 1 {pid} {pid} 0 -1 4194304 0 0 0 0 0 0 0 0 20 0 1 0 {startTime} 0 0";
        File.WriteAllText(Path.Combine(pidDir, "stat"), stat);

        if (cmdline is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(cmdline + "\0");
            File.WriteAllBytes(Path.Combine(pidDir, "cmdline"), bytes);
        }

        if (environ is { Count: > 0 })
        {
            var payload = string.Join('\0', environ) + "\0";
            File.WriteAllBytes(Path.Combine(pidDir, "environ"), Encoding.UTF8.GetBytes(payload));
        }
    }
}
