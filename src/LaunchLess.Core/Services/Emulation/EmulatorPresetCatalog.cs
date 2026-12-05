using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record EmulatorPresetDefinition(
    string PresetKey,
    string DisplayName,
    string DefaultArgumentsTemplate,
    string DefaultSystemKey,
    IReadOnlyList<string> ExecutableNames,
    IReadOnlyList<string> KnownFolderNames,
    IReadOnlyList<string>? SupportedSystemKeys = null)
{
    public bool SupportsSystem(string systemKey)
    {
        if (string.IsNullOrWhiteSpace(systemKey)) return false;
        if (string.Equals(DefaultSystemKey, systemKey, StringComparison.OrdinalIgnoreCase)) return true;
        return SupportedSystemKeys?.Contains(systemKey, StringComparer.OrdinalIgnoreCase) == true;
    }
}

internal static class EmulatorPresetCatalog
{
    public static readonly IReadOnlyList<EmulatorPresetDefinition> Presets =
    [
        new("retroarch", "RetroArch", "-L \"<core>\" \"{rom}\"", "", ["retroarch.exe"], ["RetroArch", "RetroArch-Win64"]),
        new("duckstation", "DuckStation (PS1)", "-fullscreen -- \"{rom}\"", "ps1", ["duckstation-qt-x64-ReleaseLTCG.exe", "duckstation.exe"], ["DuckStation"]),
        new("pcsx2", "PCSX2 (PS2)", "-fullscreen -batch -- \"{rom}\"", "ps2", ["pcsx2-qt.exe", "pcsx2.exe"], ["PCSX2"]),
        new("dolphin", "Dolphin (GameCube / Wii)", "-b -e \"{rom}\"", "gamecube", ["Dolphin.exe"], ["Dolphin", "Dolphin-x64"], ["gamecube", "wii"]),
        new("ppsspp", "PPSSPP (PSP)", "\"{rom}\"", "psp", ["PPSSPPWindows64.exe", "PPSSPPWindows.exe"], ["PPSSPP"]),
        new("mgba", "mGBA (GB / GBC / GBA)", "\"{rom}\"", "gba", ["mGBA.exe"], ["mGBA"], ["gba", "gbc", "gb"]),
        new("sameboy", "SameBoy (GB / GBC)", "\"{rom}\"", "gb", ["sameboy.exe"], ["SameBoy"], ["gb", "gbc"]),
        new("bgb", "BGB (GB / GBC)", "\"{rom}\"", "gb", ["bgb64.exe", "bgb.exe"], ["BGB", "bgb"], ["gb", "gbc"]),
        new("vbam", "VisualBoyAdvance-M (GB / GBC / GBA)", "\"{rom}\"", "gba", ["visualboyadvance-m.exe", "vbam.exe"], ["VisualBoyAdvance-M", "vba-m"], ["gba", "gbc", "gb"]),
        new("melonds", "melonDS (Nintendo DS)", "\"{rom}\"", "nds", ["melonDS.exe"], ["melonDS"], ["nds", "dsi"]),
        new("snes9x", "Snes9x (SNES)", "\"{rom}\"", "snes", ["snes9x-x64.exe", "snes9x.exe"], ["Snes9x", "snes9x"]),
        new("mesen", "Mesen (NES / SNES / GB)", "\"{rom}\"", "nes", ["Mesen.exe"], ["Mesen"], ["nes", "snes", "gb", "gbc", "gba", "mastersystem", "gamegear", "pcengine"]),
        new("rmg", "RMG / Project64 (N64)", "\"{rom}\"", "n64", ["RMG.exe", "Project64.exe"], ["RMG", "Project64"]),
        new("flycast", "Flycast (Dreamcast)", "\"{rom}\"", "dreamcast", ["flycast.exe"], ["Flycast"]),
        new("azahar", "Azahar / Citra (3DS)", "\"{rom}\"", "n3ds", ["azahar.exe", "citra-qt.exe"], ["Azahar", "Citra"]),
        new("ares", "ares (Multi-sistema)", "\"{rom}\"", "", ["ares.exe"], ["ares"],
            ["nes", "snes", "n64", "gb", "gbc", "gba", "megadrive", "mastersystem", "gamegear", "pcengine", "segacd"]),
        new("custom", "Emulador personalizado", "\"{rom}\"", "", [], [])
    ];

    public static EmulatorPresetDefinition? MatchPresetByExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        var fileName = Path.GetFileName(executablePath.Trim());
        if (string.IsNullOrWhiteSpace(fileName)) return null;
        return Presets.FirstOrDefault(p =>
            p.ExecutableNames.Any(exe => string.Equals(exe, fileName, StringComparison.OrdinalIgnoreCase)));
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
