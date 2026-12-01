using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

public static class EmulationSystemCatalog
{
    private static readonly IReadOnlyList<EmulationSystemDefinition> BuiltIn =
    [
        new("nes", "NES", "NES", 7, [".nes", ".unf", ".unif", ".fds", ".zip"], ["mesen", "fceumm", "nestopia", "quicknes"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "iNES / NES 2.0 (cabecera de 16 bytes omitida)"),
        new("snes", "Super Nintendo", "SNES", 3, [".sfc", ".smc", ".swc", ".fig", ".zip"], ["snes9x", "bsnes", "mesen-s"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "ROM SNES (cabecera SMC de 512 bytes omitida)"),
        new("n64", "Nintendo 64", "N64", 2, [".z64", ".v64", ".n64", ".zip"], ["mupen64plus_next", "parallel_n64"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "Normalizado a big-endian (.z64/.v64/.n64)"),
        new("gb", "Game Boy", "GB", 4, [".gb", ".zip"], ["gambatte", "sameboy", "mgba", "gearboy"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos"),
        new("gbc", "Game Boy Color", "GBC", 6, [".gbc", ".gb", ".zip"], ["gambatte", "sameboy", "mgba"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos"),
        new("gba", "Game Boy Advance", "GBA", 5, [".gba", ".zip"], ["mgba", "vba_next", "vbam", "gpsp"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos"),
        new("nds", "Nintendo DS", "NDS", 18, [".nds", ".dsi", ".zip"], ["melonds", "melondsds", "desmume"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "Cabecera NDS + ARM9 + ARM7 + banner (rc_hash_nds)"),
        new("megadrive", "Mega Drive / Genesis", "MD", 1, [".md", ".gen", ".smd", ".bin", ".zip"], ["genesis_plus_gx", "picodrive", "blastem"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos"),
        new("mastersystem", "Master System", "SMS", 11, [".sms", ".zip"], ["genesis_plus_gx", "picodrive", "smsplus", "gearsystem"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 rcheevos (cabecera de 512 bytes omitida)"),
        new("gamegear", "Game Gear", "GG", 15, [".gg", ".zip"], ["genesis_plus_gx", "gearsystem", "picodrive"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos"),
        new("pcengine", "PC Engine / TurboGrafx-16", "PCE", 8, [".pce", ".zip"], ["mednafen_pce", "mednafen_pce_fast"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 rcheevos (cabecera de 512 bytes omitida)"),
        new("atari2600", "Atari 2600", "2600", 25, [".a26", ".bin", ".zip"], ["stella", "stella2014"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos"),
        new("ps1", "PlayStation", "PS1", 12, [".m3u", ".cue", ".chd", ".iso", ".pbp"], ["swanstation", "beetle_psx_hw", "beetle_psx", "pcsx_rearmed"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "ISO-9660 + ejecutable PS-X (.cue/.iso); .chd/.pbp requieren enlace manual"),
        new("psp", "PlayStation Portable", "PSP", 41, [".iso", ".cso", ".chd", ".pbp"], ["ppsspp"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "ISO-9660 PARAM.SFO + EBOOT.BIN (.iso); .cso/.chd requieren enlace manual"),
        new("ps2", "PlayStation 2", "PS2", 21, [".iso", ".chd", ".gz", ".bin", ".cue"], ["pcsx2", "lrps2"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático; vinculación manual con RetroAchievements"),
        new("gamecube", "GameCube", "GC", 16, [".iso", ".gcm", ".rvz", ".gcz", ".ciso", ".m3u"], ["dolphin"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático; vinculación manual con RetroAchievements"),
        new("dreamcast", "Dreamcast", "DC", 40, [".chd", ".gdi", ".cdi", ".m3u"], ["flycast"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático; vinculación manual con RetroAchievements"),
        new("saturn", "Sega Saturn", "SAT", 39, [".m3u", ".cue", ".chd", ".iso"], ["mednafen_saturn", "kronos", "yabause"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático; vinculación manual con RetroAchievements"),
        new("segacd", "Sega CD", "SCD", 9, [".m3u", ".cue", ".chd", ".iso"], ["genesis_plus_gx", "picodrive"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático; vinculación manual con RetroAchievements"),
        new("n3ds", "Nintendo 3DS", "3DS", 62, [".3ds", ".cci", ".cxi", ".cia"], ["citra", "azahar"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático; vinculación manual con RetroAchievements")
    ];

    private static volatile IReadOnlyList<EmulationSystemDefinition> _pluginSystems = [];

    public static IReadOnlyList<EmulationSystemDefinition> All => _pluginSystems.Count == 0
        ? BuiltIn
        : [.. BuiltIn, .. _pluginSystems];

    internal static void SetPluginSystems(IReadOnlyList<EmulationSystemDefinition> systems)
    {
        var builtInKeys = BuiltIn.Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _pluginSystems = systems
            .Where(item => !builtInKeys.Contains(item.Key))
            .DistinctBy(item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static EmulationSystemDefinition? FindByKey(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null
            : All.FirstOrDefault(item => string.Equals(item.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    public static EmulationSystemDefinition? FindByRaConsoleId(int consoleId) =>
        consoleId <= 0 ? null : All.FirstOrDefault(item => item.RaConsoleId == consoleId);

    public static HashSet<string> ResolveExtensions(RomScanFolder folder)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(folder.ExtensionsOverride))
        {
            foreach (var raw in folder.ExtensionsOverride.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var normalized = raw.StartsWith('.') ? raw : "." + raw;
                if (normalized.Length > 1) result.Add(normalized);
            }
            if (result.Count > 0) return result;
        }
        var system = FindByKey(folder.SystemKey) ?? FindByRaConsoleId(folder.RaConsoleId);
        if (system is not null)
        {
            foreach (var ext in system.Extensions) result.Add(ext);
        }
        return result;
    }

    public static bool IsOpticalTrackExtension(string extension) =>
        extension.Equals(".bin", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".img", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".raw", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".wav", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".sub", StringComparison.OrdinalIgnoreCase)
        || extension.Equals(".ecm", StringComparison.OrdinalIgnoreCase);
}
