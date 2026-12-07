using System.Runtime.Versioning;
using LaunchLess.Platform.Linux;
using SkiaSharp;

namespace LaunchLess.Linux.Checks;

[SupportedOSPlatform("linux")]
internal static class ExtendedPlatformChecks
{
    public static void Run(string root, XdgPlatformPaths paths, Action<bool, string> check)
    {
        // 1. Per-process PipeWire/PulseAudio sink-inputs parser
        var sinkInputsJson = """
            [
              {
                "index": 42,
                "mute": false,
                "volume": { "front-left": { "value": 49152 }, "front-right": { "value": 49152 } },
                "properties": { "application.process.id": "1234", "application.name": "Hades" }
              },
              {
                "index": 43,
                "mute": true,
                "volume": { "front-left": { "value": 65536 } },
                "properties": { "application.process.id": "9999", "application.name": "Browser" }
              }
            ]
            """;
        var filtered = LinuxQuickControls.ParseSinkInputs(sinkInputsJson, [1234]);
        check(filtered.Count == 1 && filtered[0].StreamId == "42" && filtered[0].VolumePercent == 75 && !filtered[0].IsMuted,
            "PipeWire sink-inputs parser must filter by game PID and compute volume.");

        // 2. NetworkManager terse Wi-Fi parser (including escaped colons)
        var nmOutput = "*:Home\\:5G:88:WPA2\n :GuestNet:45:--\n :Home\\:5G:50:WPA2\n";
        var networks = LinuxQuickControls.ParseNmcliWifiNetworks(nmOutput);
        check(networks.Count == 2 && networks[0].Ssid == "Home:5G" && networks[0].IsConnected && networks[0].IsSecured && networks[0].SignalStrength == 88,
            "Wi-Fi parser must unescape colons, deduplicate SSIDs, and sort active network first.");
        check(networks[1].Ssid == "GuestNet" && !networks[1].IsSecured, "Open Wi-Fi networks must report IsSecured=false.");

        // 3. ddcutil brief parser
        check(LinuxQuickControls.ParseDdcutilBrightness("VCP 10 C 65 100") == 65, "ddcutil brief parser must extract brightness percent.");

        // 4. Display profile parsers (Hyprland, KScreen, xrandr)
        var hypr = LinuxDisplayProfileBackend.ParseHyprlandMonitors("""[{"name":"DP-1","width":2560,"height":1440,"refreshRate":144.0,"focused":true}]""");
        check(hypr.Count == 1 && hypr[0].Id == "DP-1" && hypr[0].Width == 2560 && hypr[0].RefreshRateHz == 144.0,
            "Hyprland display parser must read monitor dimensions and refresh rate.");
        var kscreen = LinuxDisplayProfileBackend.ParseKScreenOutputs("""{"outputs":[{"name":"HDMI-A-1","enabled":true,"priority":1,"hdr":true,"size":{"width":3840,"height":2160}}]}""");
        check(kscreen.Count == 1 && kscreen[0].HdrEnabled && kscreen[0].IsPrimary,
            "KScreen display parser must read primary and HDR state.");
        var xrandr = LinuxDisplayProfileBackend.ParseXrandrOutputs("DP-1 connected primary 1920x1080+0+0\n   1920x1080     60.00*+  144.00\n");
        check(xrandr.Count == 1 && xrandr[0].Width == 1920 && xrandr[0].Height == 1080 && xrandr[0].IsPrimary,
            "xrandr display parser must read connected active mode.");

        // 5. /proc/net/dev & hwmon parsers
        var netRx = LinuxDownloadTelemetry.ParseProcNetDevRxBytes([
            "Inter-|   Receive",
            " face |bytes packets",
            "    lo: 999999 10 0 0 0 0 0 0 999999 10 0 0 0 0 0 0",
            "  eth0: 1048576 100 0 0 0 0 0 0 0 0 0 0 0 0 0 0",
            " wlan0: 2097152 200 0 0 0 0 0 0 0 0 0 0 0 0 0 0"
        ]);
        check(netRx == 3145728, "/proc/net/dev parser must sum non-loopback RX bytes.");

        var hwmonRoot = Directory.CreateDirectory(Path.Combine(root, "hwmon")).FullName;
        var cpuHw = Directory.CreateDirectory(Path.Combine(hwmonRoot, "hwmon0")).FullName;
        File.WriteAllText(Path.Combine(cpuHw, "name"), "k10temp\n");
        File.WriteAllText(Path.Combine(cpuHw, "temp1_input"), "62500\n");
        var gpuHw = Directory.CreateDirectory(Path.Combine(hwmonRoot, "hwmon1")).FullName;
        File.WriteAllText(Path.Combine(gpuHw, "name"), "amdgpu\n");
        File.WriteAllText(Path.Combine(gpuHw, "temp1_input"), "58000\n");
        var (cpuT, gpuT) = LinuxPerformanceTelemetry.ReadHwmonTemperatures(hwmonRoot);
        check(cpuT == 62.5 && gpuT == 58.0, "hwmon reader must report CPU and GPU temperatures in Celsius.");

        // 6. ProcStat parser & pause exclusion & paused.json recovery
        var stat = LinuxProcfs.ParseProcStat(500, "500 (pipewire) S 1 500 500 0 -1 4194304 0 0 0 0 0 0 0 0 20 0 1 0 123456 0 0");
        check(stat is { Id: 500, ParentId: 1, Session: 500, StartTime: 123456, CommandName: "pipewire" },
            "ProcStat parser must capture PPID, session, start time, and command name.");
        check(LinuxSuspensionGuard.IsExcludedFromPause("pipewire") && !LinuxSuspensionGuard.IsExcludedFromPause("HollowKnight.exe"),
            "Suspension guard must exclude system audio daemons from SIGSTOP.");

        var pauseRuntime = Path.Combine(root, "pause-runtime");
        LinuxSuspensionGuard.SavePausedState(pauseRuntime, [new LinuxPausedStateEntry(99999999, 123, null)]);
        check(File.Exists(LinuxSuspensionGuard.GetPausedStateFilePath(pauseRuntime)), "SavePausedState must persist paused.json.");
        _ = LinuxSuspensionGuard.RecoverOrphanedPausedProcesses(pauseRuntime);
        check(!File.Exists(LinuxSuspensionGuard.GetPausedStateFilePath(pauseRuntime)), "RecoverOrphanedPausedProcesses must clean up paused.json.");

        // 7. Overlay environment detector
        var gamescopeEnv = new LinuxGameOverlayHost(k => k == "LAUNCHLESS_GAMESCOPE_SESSION" ? "1" : null).DetectEnvironment();
        check(gamescopeEnv.SessionKind == "Gamescope" && gamescopeEnv.SupportsNativeOverlay, "Gamescope overlay env must be detected.");
        var wlrootsEnv = new LinuxGameOverlayHost(k => k == "HYPRLAND_INSTANCE_SIGNATURE" ? "abc" : null).DetectEnvironment();
        check(wlrootsEnv.SessionKind == "Wayland-wlroots" && wlrootsEnv.SupportsNativeOverlay, "wlroots overlay env must be detected.");
        var waylandEnv = new LinuxGameOverlayHost(k => k == "WAYLAND_DISPLAY" ? "wayland-0" : null).DetectEnvironment();
        check(waylandEnv.SessionKind == "Wayland-Desktop" && !waylandEnv.SupportsNativeOverlay, "GNOME/KDE Wayland must report focus handoff mode.");

        // 8. Media thumbnail disk cache
        var imgPath = Path.Combine(root, "capture-sample.png");
        using (var bmp = new SKBitmap(64, 36))
        {
            bmp.Erase(new SKColor(10, 200, 120, 255));
            using var img = SKImage.FromBitmap(bmp);
            using var enc = img.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(imgPath, enc.ToArray());
        }
        var cache = new LinuxMediaThumbnailCache(paths.CacheDirectory);
        var thumb = cache.GetOrCreateThumbnailAsync(imgPath, 32, 32).GetAwaiter().GetResult();
        check(thumb is not null && File.Exists(thumb), "LinuxMediaThumbnailCache must generate and persist PNG thumbnails.");

        // 9. Complete LinuxPlatform adapters + managed umu-run discovery + SDL3 WAV PCM16 parser
        var platform = new LinuxPlatform(paths);
        check(platform.ProcessTracker is not null
            && platform.GameSuspension is not null
            && platform.GameLauncher is not null
            && platform.CompatibilityRuntimes is not null
            && platform.StoreScanner is not null
            && platform.AudioPlayback is not null
            && platform.AuthBrowser is not null,
            "LinuxPlatform must expose all core platform adapters without null stubs.");

        var managedUmuDir = Path.Combine(paths.DataDirectory, "Runtimes", "umu");
        Directory.CreateDirectory(managedUmuDir);
        var fakeUmu = Path.Combine(managedUmuDir, "umu-run");
        File.WriteAllText(fakeUmu, "#!/bin/sh\n");
        File.SetUnixFileMode(fakeUmu, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var managedLauncher = LinuxGameLauncher.CreateFor(paths);
        check(string.Equals(managedLauncher.LocateExecutable("umu-run"), fakeUmu, StringComparison.Ordinal),
            "LinuxGameLauncher.CreateFor must locate managed Runtimes/umu/umu-run.");

        var wavPath = Path.Combine(root, "ui-click.wav");
        var synthWave = LaunchLess.Desktop.Services.Media.UiSoundSynth.ToWave(
            LaunchLess.Desktop.Services.Media.UiSoundSynth.Render(LaunchLess.Desktop.Services.Media.UiSound.Confirm));
        File.WriteAllBytes(wavPath, synthWave);
        check(LinuxSdlAudioBackend.TryReadWavePcm16(wavPath, out var pcm, out var rate, out var ch) && pcm.Length > 0 && rate > 0 && ch == 1,
            "LinuxSdlAudioBackend must parse PCM16 WAV buffers.");

        var extPackage = LinuxExternalLauncherDiscovery.ToImportPackage("Heroic", "heroic", [
            new LinuxDiscoveredExternalGame("Heroic", "Epic", "epic-1", "Hades", fakeUmu, managedUmuDir, null, false)
        ]);
        check(extPackage.SourceKind == "Heroic" && extPackage.Games.Count == 1 && extPackage.Games[0].Title == "Hades",
            "LinuxExternalLauncherDiscovery.ToImportPackage must produce LibraryImportEngine packages.");
    }
}
