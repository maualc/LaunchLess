using System.Diagnostics;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxEmulatorOption(EmulatorProfile Profile, IReadOnlyList<string> Systems)
{
    public override string ToString() => Profile.Name;
}

[SupportedOSPlatform("linux")]
public sealed class LinuxEmulatorDiscovery(XdgPlatformPaths paths, LinuxGameLauncher launcher)
{
    private sealed record Preset(string Key, string Name, string[] Executables, string? FlatpakId, string[] Systems, string Arguments = "{rom}");

    private static readonly Preset[] Presets =
    [
        new("duckstation", "DuckStation", ["duckstation-qt", "duckstation"], "org.duckstation.DuckStation", ["ps1"], "-fullscreen -- {rom}"),
        new("pcsx2", "PCSX2", ["pcsx2-qt", "pcsx2"], "net.pcsx2.PCSX2", ["ps2"], "-fullscreen -batch -- {rom}"),
        new("dolphin", "Dolphin", ["dolphin-emu"], "org.DolphinEmu.dolphin-emu", ["gamecube", "wii"], "-b -e {rom}"),
        new("ppsspp", "PPSSPP", ["PPSSPPSDL", "PPSSPPQt", "ppsspp"], "org.ppsspp.PPSSPP", ["psp"]),
        new("mgba", "mGBA", ["mgba-qt", "mgba"], "io.mgba.mGBA", ["gba", "gbc", "gb"]),
        new("sameboy", "SameBoy", ["sameboy"], "io.github.sameboy.SameBoy", ["gb", "gbc"]),
        new("vbam", "VisualBoyAdvance-M", ["visualboyadvance-m", "vbam"], "com.vba_m.visualboyadvance-m", ["gba", "gbc", "gb"]),
        new("melonds", "melonDS", ["melonDS", "melonds"], "net.kuribo64.melonDS", ["nds", "dsi"]),
        new("snes9x", "Snes9x", ["snes9x-gtk", "snes9x"], "com.snes9x.Snes9x", ["snes"]),
        new("mesen", "Mesen", ["mesen", "Mesen"], null, ["nes", "snes", "gb", "gbc", "gba", "mastersystem", "gamegear", "pcengine"]),
        new("rmg", "RMG", ["RMG", "rmg"], "com.github.Rosalie241.RMG", ["n64"]),
        new("flycast", "Flycast", ["flycast"], "org.flycast.Flycast", ["dreamcast"]),
        new("azahar", "Azahar", ["azahar"], "org.azahar_emu.Azahar", ["n3ds"]),
        new("ares", "ares", ["ares"], "dev.ares.ares", ["nes", "snes", "n64", "gb", "gbc", "gba", "megadrive", "mastersystem", "gamegear", "pcengine", "segacd", "sega32x", "ngpc", "wonderswan", "colecovision", "msx"]),
        new("retroarch", "RetroArch", ["retroarch"], "org.libretro.RetroArch", ["nes", "snes", "n64", "gb", "gbc", "gba", "nds", "megadrive", "mastersystem", "gamegear", "pcengine", "atari2600", "ps1", "psp", "arcade", "neogeo"], "{rom}"),
        new("rpcs3", "RPCS3", ["rpcs3"], "net.rpcs3.RPCS3", ["ps3"], "--no-gui {rom}"),
        new("cemu", "Cemu", ["Cemu", "cemu"], "info.cemu.Cemu", ["wiiu"], "-f -g {rom}"),
        new("xenia", "Xenia", ["xenia_canary", "xenia"], null, ["xbox360"], "--fullscreen {rom}"),
        new("xemu", "Xemu", ["xemu"], "app.xemu.xemu", ["xbox"], "-full-screen -dvd_path {rom}"),
        new("mame", "MAME", ["mame"], "org.mamedev.MAME", ["arcade", "neogeo"]),
        new("fbneo", "FinalBurn Neo", ["fbneo", "fbneo64"], null, ["arcade", "neogeo"]),
        new("scummvm", "ScummVM", ["scummvm"], "org.scummvm.ScummVM", ["scummvm"], "--fullscreen {rom}"),
        new("dosbox-x", "DOSBox-X", ["dosbox-x"], "com.dosbox_x.DOSBox-X", ["dos"], "-fullscreen {rom}"),
        new("dosbox-staging", "DOSBox Staging", ["dosbox"], "io.github.dosbox-staging", ["dos"], "--fullscreen {rom}"),
        new("vita3k", "Vita3K", ["Vita3K", "vita3k"], null, ["psvita"], "-r {rom}"),
        new("redream", "Redream", ["redream"], null, ["dreamcast"]),
        new("mednafen", "Mednafen", ["mednafen"], null, ["saturn", "ps1", "pcengine", "pcenginecd", "gba", "gb", "gbc", "nes", "snes", "megadrive", "mastersystem", "gamegear", "atarilynx", "ngpc", "wonderswan", "virtualboy"]),
        new("vice", "VICE", ["x64sc", "x64"], "net.sf.VICE", ["c64"], "-fullscreen {rom}"),
        new("fsuae", "FS-UAE", ["fs-uae"], "net.fsuae.FS-UAE", ["amiga"], "--fullscreen {rom}"),
        new("pico8", "PICO-8", ["pico8", "pico8_64"], null, ["pico8"], "-run {rom}"),
        new("tic80", "TIC-80", ["tic80"], "com.tic80.TIC_80", ["tic80"]),
        new("retrodeck", "RetroDECK", ["retrodeck"], "net.retrodeck.retrodeck", ["nes", "snes", "n64", "gb", "gbc", "gba", "nds", "ps1", "ps2", "psp", "gamecube", "wii", "dreamcast", "megadrive", "arcade"], "{rom}")
    ];

    public async Task<(bool HasAccess, string? Warning)> CheckFlatpakRomAccessAsync(string flatpakAppId, string romDirectory, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(flatpakAppId) || string.IsNullOrWhiteSpace(romDirectory))
            return (true, null);
        var insideFlatpak = File.Exists("/.flatpak-info");
        var flatpak = launcher.LocateExecutable(insideFlatpak ? "flatpak-spawn" : "flatpak");
        if (flatpak is null) return (true, null);
        var output = await RunFlatpakPermissionsAsync(flatpak, insideFlatpak, flatpakAppId, ct).ConfigureAwait(false);
        if (output is null) return (true, null);
        var hasAccess = HasFlatpakFilesystemAccess(output, romDirectory, paths.HomeDirectory);
        return hasAccess
            ? (true, null)
            : (false, $"Flatpak emulator '{flatpakAppId}' may lack sandbox permission for '{romDirectory}'. Grant access with: flatpak override --user --filesystem=\"{romDirectory}\" {flatpakAppId}");
    }

    internal static bool HasFlatpakFilesystemAccess(string permissionsOutput, string romDirectory, string homeDirectory)
    {
        var fullRom = Path.TrimEndingDirectorySeparator(Path.GetFullPath(romDirectory));
        var fullHome = Path.TrimEndingDirectorySeparator(Path.GetFullPath(homeDirectory));
        foreach (var raw in permissionsOutput.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("filesystems=", StringComparison.OrdinalIgnoreCase)) continue;
            var entries = line["filesystems=".Length..].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var rawEntry in entries)
            {
                if (rawEntry.StartsWith('!')) continue;
                var entry = rawEntry.Split(':', 2)[0];
                if (entry is "host" or "host-os" or "host-etc") return true;
                if (entry == "home" && (fullRom == fullHome || fullRom.StartsWith(fullHome + "/", StringComparison.Ordinal))) return true;
                if (entry.StartsWith("~/", StringComparison.Ordinal))
                {
                    var expanded = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(fullHome, entry[2..])));
                    if (fullRom == expanded || fullRom.StartsWith(expanded + "/", StringComparison.Ordinal)) return true;
                }
                else if (entry.StartsWith('/'))
                {
                    var expanded = Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry));
                    if (fullRom == expanded || fullRom.StartsWith(expanded + "/", StringComparison.Ordinal)) return true;
                }
            }
        }
        return false;
    }

    private static async Task<string?> RunFlatpakPermissionsAsync(string executable, bool host, string appId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var command = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (host) { command.ArgumentList.Add("--host"); command.ArgumentList.Add("flatpak"); }
        command.ArgumentList.Add("info");
        command.ArgumentList.Add("--show-permissions");
        command.ArgumentList.Add(appId);
        try
        {
            using var process = Process.Start(command);
            if (process is null) return null;
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return process.ExitCode == 0 ? await stdout.ConfigureAwait(false) : null;
        }
        catch { return null; }
    }

    public static IReadOnlyList<(string PresetKey, string DisplayName, string? WebsiteUrl)> BuiltInPresetsForAudit =>
        Presets.Select(p => (p.Key, p.Name, (string?)null)).ToArray();

    public async Task<IReadOnlyList<LinuxEmulatorOption>> FindAsync(CancellationToken ct = default)
    {
        var insideFlatpak = File.Exists("/.flatpak-info");
        var flatpak = launcher.LocateExecutable(insideFlatpak ? "flatpak-spawn" : "flatpak");
        var hostArguments = insideFlatpak ? "--host flatpak " : "";
        var installed = flatpak is null ? [] : await ReadFlatpakApplicationsAsync(flatpak, insideFlatpak, ct).ConfigureAwait(false);
        var appImages = DiscoverAppImages();
        var results = new List<LinuxEmulatorOption>();
        foreach (var preset in Presets)
        {
            ct.ThrowIfCancellationRequested();
            if (preset.Executables.Select(launcher.LocateExecutable).FirstOrDefault(path => path is not null) is { } native)
                results.Add(CreateProfile(preset, preset.Name, native, preset.Arguments));

            var image = appImages.FirstOrDefault(path => Path.GetFileName(path).StartsWith(preset.Key, StringComparison.OrdinalIgnoreCase));
            if (image is not null)
                results.Add(CreateProfile(preset, $"{preset.Name} (AppImage)", image, preset.Arguments));

            if (flatpak is not null && preset.FlatpakId is { } app && installed.Contains(app))
            {
                var args = $"{hostArguments}run --file-forwarding {app} {preset.Arguments.Replace("{rom}", "@@ {rom} @@", StringComparison.Ordinal)}";
                results.Add(CreateProfile(preset, $"{preset.Name} (Flatpak)", flatpak, args));
            }
        }
        return results.OrderBy(result => result.Profile.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private string[] DiscoverAppImages()
    {
        string[] roots = [Path.Combine(paths.HomeDirectory, "Applications"), Path.Combine(paths.HomeDirectory, "Emulation", "tools", "launchers")];
        List<string> files = [];
        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                files.AddRange(Directory.EnumerateFiles(root).Where(path => Path.GetExtension(path).Equals(".AppImage", StringComparison.OrdinalIgnoreCase)
                    && FileSystemPaths.HasExecuteBits(path)));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return files.OrderBy(path => path, StringComparer.Ordinal).ToArray();
    }

    private static LinuxEmulatorOption CreateProfile(Preset preset, string name, string binary, string arguments) =>
        new(new EmulatorProfile(0, name, preset.Key, binary, arguments, Path.GetDirectoryName(binary)!, "", preset.Systems[0],
            IsAutoDetected: true, IsEnabled: true, DateTimeOffset.UtcNow), preset.Systems);

    private static async Task<string[]> ReadFlatpakApplicationsAsync(string executable, bool host, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var command = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        if (host)
        {
            command.ArgumentList.Add("--host");
            command.ArgumentList.Add("flatpak");
        }
        foreach (var argument in new[] { "list", "--app", "--columns=application" }) command.ArgumentList.Add(argument);
        Process? process = null;
        try
        {
            process = Process.Start(command);
            if (process is null) return [];
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await Task.WhenAll(output, errors, process.WaitForExitAsync(timeout.Token)).ConfigureAwait(false);
            return process.ExitCode == 0 ? (await output.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        }
        catch (OperationCanceledException)
        {
            if (process is { HasExited: false })
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
            }
            ct.ThrowIfCancellationRequested();
            return [];
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return []; }
        finally { process?.Dispose(); }
    }
}
