using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record EmulatorPresetDefinition(
    string PresetKey,
    string DisplayName,
    string DefaultArgumentsTemplate,
    string DefaultSystemKey,
    IReadOnlyList<string> ExecutableNames,
    IReadOnlyList<string> KnownFolderNames,
    IReadOnlyList<string>? SupportedSystemKeys = null,
    string? OfficialWebsiteUrl = null,
    string? WingetId = null,
    string? FlathubAppId = null,
    bool SupportsCompressedRoms = true)
{
    public bool SupportsSystem(string systemKey)
    {
        if (string.IsNullOrWhiteSpace(systemKey)) return false;
        if (string.Equals(DefaultSystemKey, systemKey, StringComparison.OrdinalIgnoreCase)) return true;
        return SupportedSystemKeys?.Contains(systemKey, StringComparer.OrdinalIgnoreCase) == true;
    }
}

public static class EmulatorPresetCatalog
{
    public static readonly IReadOnlyList<EmulatorPresetDefinition> Presets =
    [
        // Original 16 presets (keys, executable names & default args preserved)
        new("retroarch", "RetroArch", "-L \"<core>\" \"{rom}\"", "", ["retroarch.exe"], ["RetroArch", "RetroArch-Win64"],
            OfficialWebsiteUrl: "https://www.retroarch.com/", WingetId: "Libretro.RetroArch", FlathubAppId: "org.libretro.RetroArch", SupportsCompressedRoms: true),
        new("duckstation", "DuckStation (PS1)", "-fullscreen -- \"{rom}\"", "ps1", ["duckstation-qt-x64-ReleaseLTCG.exe", "duckstation.exe"], ["DuckStation"],
            OfficialWebsiteUrl: "https://www.duckstation.org/", WingetId: null, FlathubAppId: "org.duckstation.DuckStation", SupportsCompressedRoms: false),
        new("pcsx2", "PCSX2 (PS2)", "-fullscreen -batch -- \"{rom}\"", "ps2", ["pcsx2-qt.exe", "pcsx2.exe"], ["PCSX2"],
            OfficialWebsiteUrl: "https://pcsx2.net/", WingetId: "PCSX2Team.PCSX2", FlathubAppId: "net.pcsx2.PCSX2", SupportsCompressedRoms: false),
        new("dolphin", "Dolphin (GameCube / Wii)", "-b -e \"{rom}\"", "gamecube", ["Dolphin.exe"], ["Dolphin", "Dolphin-x64"], ["gamecube", "wii"],
            OfficialWebsiteUrl: "https://dolphin-emu.org/", WingetId: "DolphinEmu.Dolphin", FlathubAppId: "org.DolphinEmu.dolphin-emu", SupportsCompressedRoms: false),
        new("ppsspp", "PPSSPP (PSP)", "\"{rom}\"", "psp", ["PPSSPPWindows64.exe", "PPSSPPWindows.exe"], ["PPSSPP"],
            OfficialWebsiteUrl: "https://www.ppsspp.org/", WingetId: "PPSSPPTeam.PPSSPP", FlathubAppId: "org.ppsspp.PPSSPP", SupportsCompressedRoms: true),
        new("mgba", "mGBA (GB / GBC / GBA)", "\"{rom}\"", "gba", ["mGBA.exe"], ["mGBA"], ["gba", "gbc", "gb"],
            OfficialWebsiteUrl: "https://mgba.io/", WingetId: "mGBA.mGBA", FlathubAppId: "io.mgba.mGBA", SupportsCompressedRoms: true),
        new("sameboy", "SameBoy (GB / GBC)", "\"{rom}\"", "gb", ["sameboy.exe"], ["SameBoy"], ["gb", "gbc"],
            OfficialWebsiteUrl: "https://sameboy.github.io/", WingetId: null, FlathubAppId: "io.github.sameboy.SameBoy", SupportsCompressedRoms: false),
        new("bgb", "BGB (GB / GBC)", "\"{rom}\"", "gb", ["bgb64.exe", "bgb.exe"], ["BGB", "bgb"], ["gb", "gbc"],
            OfficialWebsiteUrl: "https://bgb.bircd.org/", WingetId: null, FlathubAppId: null, SupportsCompressedRoms: true),
        new("vbam", "VisualBoyAdvance-M (GB / GBC / GBA)", "\"{rom}\"", "gba", ["visualboyadvance-m.exe", "vbam.exe"], ["VisualBoyAdvance-M", "vba-m"], ["gba", "gbc", "gb"],
            OfficialWebsiteUrl: "https://vba-m.com/", WingetId: null, FlathubAppId: "com.vba_m.visualboyadvance-m", SupportsCompressedRoms: true),
        new("melonds", "melonDS (Nintendo DS)", "\"{rom}\"", "nds", ["melonDS.exe"], ["melonDS"], ["nds", "dsi"],
            OfficialWebsiteUrl: "https://melonds.kuribo64.net/", WingetId: null, FlathubAppId: "net.kuribo64.melonDS", SupportsCompressedRoms: true),
        new("snes9x", "Snes9x (SNES)", "\"{rom}\"", "snes", ["snes9x-x64.exe", "snes9x.exe"], ["Snes9x", "snes9x"],
            OfficialWebsiteUrl: "https://www.snes9x.com/", WingetId: null, FlathubAppId: "com.snes9x.Snes9x", SupportsCompressedRoms: true),
        new("mesen", "Mesen (NES / SNES / GB)", "\"{rom}\"", "nes", ["Mesen.exe"], ["Mesen"], ["nes", "snes", "gb", "gbc", "gba", "mastersystem", "gamegear", "pcengine"],
            OfficialWebsiteUrl: "https://www.mesen.ca/", WingetId: null, FlathubAppId: null, SupportsCompressedRoms: true),
        new("rmg", "RMG / Project64 (N64)", "\"{rom}\"", "n64", ["RMG.exe", "Project64.exe"], ["RMG", "Project64"],
            OfficialWebsiteUrl: "https://github.com/Rosalie241/RMG", WingetId: null, FlathubAppId: "com.github.Rosalie241.RMG", SupportsCompressedRoms: true),
        new("flycast", "Flycast (Dreamcast)", "\"{rom}\"", "dreamcast", ["flycast.exe"], ["Flycast"],
            OfficialWebsiteUrl: "https://github.com/flyinghead/flycast", WingetId: null, FlathubAppId: "org.flycast.Flycast", SupportsCompressedRoms: true),
        new("azahar", "Azahar / Citra (3DS)", "\"{rom}\"", "n3ds", ["azahar.exe", "citra-qt.exe"], ["Azahar", "Citra"],
            OfficialWebsiteUrl: "https://azahar-emu.org/", WingetId: null, FlathubAppId: "org.azahar_emu.Azahar", SupportsCompressedRoms: false),
        new("ares", "ares (Multi-sistema)", "\"{rom}\"", "", ["ares.exe"], ["ares"],
            ["nes", "snes", "n64", "gb", "gbc", "gba", "megadrive", "mastersystem", "gamegear", "pcengine", "segacd", "sega32x", "ngpc", "wonderswan", "colecovision", "msx"],
            OfficialWebsiteUrl: "https://ares-emu.net/", WingetId: null, FlathubAppId: "dev.ares.ares", SupportsCompressedRoms: true),

        // Expanded safe open-source & classic presets (Phase E1)
        new("rpcs3", "RPCS3 (PS3)", "--no-gui \"{rom}\"", "ps3", ["rpcs3.exe"], ["RPCS3", "rpcs3"],
            OfficialWebsiteUrl: "https://rpcs3.net/", WingetId: null, FlathubAppId: "net.rpcs3.RPCS3", SupportsCompressedRoms: false),
        new("cemu", "Cemu (Wii U)", "-f -g \"{rom}\"", "wiiu", ["Cemu.exe"], ["Cemu", "cemu"],
            OfficialWebsiteUrl: "https://cemu.info/", WingetId: "Cemu.Cemu", FlathubAppId: "info.cemu.Cemu", SupportsCompressedRoms: false),
        new("xenia", "Xenia (Xbox 360)", "--fullscreen \"{rom}\"", "xbox360", ["xenia_canary.exe", "xenia.exe"], ["Xenia", "xenia"],
            OfficialWebsiteUrl: "https://xenia.jp/", WingetId: null, FlathubAppId: null, SupportsCompressedRoms: false),
        new("xemu", "Xemu (Xbox)", "-full-screen -dvd_path \"{rom}\"", "xbox", ["xemu.exe"], ["xemu", "Xemu"],
            OfficialWebsiteUrl: "https://xemu.app/", WingetId: null, FlathubAppId: "app.xemu.xemu", SupportsCompressedRoms: false),
        new("mame", "MAME (Arcade)", "\"{rom}\"", "arcade", ["mame.exe", "mame64.exe"], ["MAME", "mame"], ["arcade", "neogeo"],
            OfficialWebsiteUrl: "https://www.mamedev.org/", WingetId: "MAMEdev.MAME", FlathubAppId: "org.mamedev.MAME", SupportsCompressedRoms: true),
        new("fbneo", "FinalBurn Neo (Arcade)", "\"{rom}\"", "arcade", ["fbneo64.exe", "fbneo.exe"], ["FBNeo", "FinalBurnNeo"], ["arcade", "neogeo"],
            OfficialWebsiteUrl: "https://github.com/finalburnneo/FBNeo", WingetId: null, FlathubAppId: null, SupportsCompressedRoms: true),
        new("scummvm", "ScummVM (Aventuras gráficas)", "--fullscreen \"{rom}\"", "scummvm", ["scummvm.exe"], ["ScummVM"],
            OfficialWebsiteUrl: "https://www.scummvm.org/", WingetId: "ScummVM.ScummVM", FlathubAppId: "org.scummvm.ScummVM", SupportsCompressedRoms: false),
        new("dosbox-x", "DOSBox-X (MS-DOS)", "-fullscreen \"{rom}\"", "dos", ["dosbox-x.exe"], ["DOSBox-X"],
            OfficialWebsiteUrl: "https://dosbox-x.com/", WingetId: "joncampbell123.DOSBox-X", FlathubAppId: "com.dosbox_x.DOSBox-X", SupportsCompressedRoms: false),
        new("dosbox-staging", "DOSBox Staging (MS-DOS)", "--fullscreen \"{rom}\"", "dos", ["dosbox.exe"], ["DOSBox Staging", "dosbox-staging"],
            OfficialWebsiteUrl: "https://www.dosbox-staging.org/", WingetId: "DOSBoxStaging.DOSBoxStaging", FlathubAppId: "io.github.dosbox-staging", SupportsCompressedRoms: false),
        new("vita3k", "Vita3K (PS Vita)", "-r \"{rom}\"", "psvita", ["Vita3K.exe"], ["Vita3K"],
            OfficialWebsiteUrl: "https://vita3k.org/", WingetId: null, FlathubAppId: null, SupportsCompressedRoms: true),
        new("redream", "Redream (Dreamcast)", "\"{rom}\"", "dreamcast", ["redream.exe"], ["Redream", "redream"],
            OfficialWebsiteUrl: "https://redream.io/", WingetId: null, FlathubAppId: null, SupportsCompressedRoms: false),
        new("mednafen", "Mednafen (Multi-sistema)", "\"{rom}\"", "saturn", ["mednafen.exe"], ["Mednafen", "mednafen"],
            ["saturn", "ps1", "pcengine", "pcenginecd", "gba", "gb", "gbc", "nes", "snes", "megadrive", "mastersystem", "gamegear", "atarilynx", "ngpc", "wonderswan", "virtualboy"],
            OfficialWebsiteUrl: "https://mednafen.github.io/", WingetId: null, FlathubAppId: null, SupportsCompressedRoms: true),
        new("vice", "VICE (Commodore 64)", "-fullscreen \"{rom}\"", "c64", ["x64sc.exe", "x64.exe"], ["VICE", "GTK3VICE"],
            OfficialWebsiteUrl: "https://vice-emu.sourceforge.io/", WingetId: null, FlathubAppId: "net.sf.VICE", SupportsCompressedRoms: true),
        new("fsuae", "FS-UAE (Amiga)", "--fullscreen \"{rom}\"", "amiga", ["fs-uae.exe", "fs-uae-launcher.exe"], ["FS-UAE"],
            OfficialWebsiteUrl: "https://fs-uae.net/", WingetId: null, FlathubAppId: "net.fsuae.FS-UAE", SupportsCompressedRoms: true),
        new("pico8", "PICO-8 / TIC-80 (Fantasy)", "-run \"{rom}\"", "pico8", ["pico8.exe", "tic80.exe"], ["PICO-8", "TIC-80"], ["pico8", "tic80"],
            OfficialWebsiteUrl: "https://tic80.com/", WingetId: null, FlathubAppId: "com.tic80.TIC_80", SupportsCompressedRoms: false),
        new("custom", "Emulador personalizado", "\"{rom}\"", "", [], [])
    ];

    public static EmulatorPresetDefinition? FindByKey(string? presetKey) =>
        string.IsNullOrWhiteSpace(presetKey) ? null
            : Presets.FirstOrDefault(p => string.Equals(p.PresetKey, presetKey.Trim(), StringComparison.OrdinalIgnoreCase));

    public static EmulatorPresetDefinition? MatchPresetByExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        var fileName = Path.GetFileName(executablePath.Trim());
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        var stem = fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? fileName[..^4]
            : fileName;
        return Presets.FirstOrDefault(p =>
            p.ExecutableNames.Any(exe =>
                string.Equals(exe, fileName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileNameWithoutExtension(exe), stem, StringComparison.OrdinalIgnoreCase))
            || string.Equals(p.PresetKey, stem, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(p.FlathubAppId) && executablePath.Contains(p.FlathubAppId, StringComparison.OrdinalIgnoreCase)));
    }

    public static EmulatorProfile? FindBestEmulatorForSystem(
        IReadOnlyList<EmulatorProfile> profiles,
        string? systemKey,
        long? explicitProfileId = null)
    {
        if (explicitProfileId is { } id)
        {
            var exact = profiles.FirstOrDefault(e => e.Id == id);
            if (exact is not null) return exact;
        }

        var enabled = profiles.Where(e => e.IsEnabled).ToArray();
        if (enabled.Length == 0) return null;

        if (!string.IsNullOrWhiteSpace(systemKey))
        {
            var direct = enabled.FirstOrDefault(e => string.Equals(e.SystemKey, systemKey, StringComparison.OrdinalIgnoreCase));
            if (direct is not null) return direct;

            var byPreset = enabled.FirstOrDefault(e =>
            {
                var preset = Presets.FirstOrDefault(p => string.Equals(p.PresetKey, e.PresetKey, StringComparison.OrdinalIgnoreCase))
                    ?? MatchPresetByExecutable(e.ExecutablePath);
                return preset?.SupportsSystem(systemKey) == true;
            });
            if (byPreset is not null) return byPreset;
        }

        return enabled.FirstOrDefault(e => string.IsNullOrWhiteSpace(e.SystemKey))
            ?? enabled.FirstOrDefault();
    }
}
