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

    private static readonly Dictionary<string, string> PrimaryExtensionToSystem = new(StringComparer.OrdinalIgnoreCase)
    {
        [".gb"] = "gb",
        [".gbc"] = "gbc",
        [".gba"] = "gba",
        [".nes"] = "nes",
        [".unf"] = "nes",
        [".unif"] = "nes",
        [".fds"] = "nes",
        [".sfc"] = "snes",
        [".smc"] = "snes",
        [".swc"] = "snes",
        [".fig"] = "snes",
        [".z64"] = "n64",
        [".v64"] = "n64",
        [".n64"] = "n64",
        [".nds"] = "nds",
        [".dsi"] = "nds",
        [".3ds"] = "n3ds",
        [".cci"] = "n3ds",
        [".cxi"] = "n3ds",
        [".cia"] = "n3ds",
        [".md"] = "megadrive",
        [".gen"] = "megadrive",
        [".smd"] = "megadrive",
        [".sms"] = "mastersystem",
        [".gg"] = "gamegear",
        [".pce"] = "pcengine",
        [".a26"] = "atari2600",
        [".gcm"] = "gamecube",
        [".rvz"] = "gamecube",
        [".gcz"] = "gamecube",
        [".gdi"] = "dreamcast",
        [".cdi"] = "dreamcast",
        [".cso"] = "psp"
    };

    public static EmulationSystemDefinition? GuessSystemForFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        var ext = Path.GetExtension(filePath);
        if (!string.IsNullOrWhiteSpace(ext) && PrimaryExtensionToSystem.TryGetValue(ext, out var directKey))
        {
            var direct = FindByKey(directKey);
            if (direct is not null) return direct;
        }

        // Check plugin-contributed or built-in unique extensions.
        if (!string.IsNullOrWhiteSpace(ext)
            && !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".iso", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".chd", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".bin", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".cue", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase))
        {
            var uniqueMatches = All.Where(s => s.Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase)).Take(2).ToArray();
            if (uniqueMatches.Length == 1) return uniqueMatches[0];
        }

        var parentDir = Path.GetFileName(Path.GetDirectoryName(filePath) ?? "");
        return GuessSystemFromFolderName(parentDir);
    }

    public static EmulationSystemDefinition? GuessSystemForFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return null;

        var votes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var checkedFiles = 0;
        const int maxFilesToInspect = 200;

        void InspectDirectory(string dir, int depth)
        {
            if (checkedFiles >= maxFilesToInspect) return;
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (++checkedFiles > maxFilesToInspect) break;
                    var ext = Path.GetExtension(file);
                    if (string.IsNullOrWhiteSpace(ext)) continue;
                    if (PrimaryExtensionToSystem.TryGetValue(ext, out var sysKey))
                    {
                        votes[sysKey] = votes.GetValueOrDefault(sysKey) + 1;
                    }
                    else if (!ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
                             && !ext.Equals(".iso", StringComparison.OrdinalIgnoreCase)
                             && !ext.Equals(".chd", StringComparison.OrdinalIgnoreCase)
                             && !ext.Equals(".bin", StringComparison.OrdinalIgnoreCase)
                             && !ext.Equals(".cue", StringComparison.OrdinalIgnoreCase)
                             && !ext.Equals(".m3u", StringComparison.OrdinalIgnoreCase))
                    {
                        var matches = All.Where(s => s.Extensions.Contains(ext, StringComparer.OrdinalIgnoreCase)).Take(2).ToArray();
                        if (matches.Length == 1)
                            votes[matches[0].Key] = votes.GetValueOrDefault(matches[0].Key) + 1;
                    }
                }
                if (depth < 1 && checkedFiles < maxFilesToInspect)
                {
                    foreach (var sub in Directory.EnumerateDirectories(dir))
                        InspectDirectory(sub, depth + 1);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                AppDiagnosticsLog.Warning("Emulation", $"Could not inspect folder '{dir}' for console detection", error);
            }
        }

        InspectDirectory(folderPath, 0);
        if (votes.Count > 0)
        {
            var topKey = votes.OrderByDescending(kv => kv.Value).First().Key;
            if (FindByKey(topKey) is { } detected) return detected;
        }

        return GuessSystemFromFolderName(Path.GetFileName(folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
    }

    public static string BuildRomFileDialogFilter()
    {
        var allExts = All
            .SelectMany(s => s.Extensions)
            .Where(ext => !string.IsNullOrWhiteSpace(ext))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(ext => ext, StringComparer.OrdinalIgnoreCase)
            .Select(ext => "*" + ext)
            .ToArray();
        var pattern = string.Join(";", allExts);
        return $"ROMs ({pattern})|{pattern}|{LocalizationService.Translate("Todos los archivos (*.*)|*.*")}";
    }

    private static EmulationSystemDefinition? GuessSystemFromFolderName(string? folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName)) return null;
        var clean = folderName.Trim();
        return All.FirstOrDefault(s =>
            string.Equals(s.Key, clean, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.ShortName, clean, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.DisplayName, clean, StringComparison.OrdinalIgnoreCase)
            || clean.Contains(s.DisplayName, StringComparison.OrdinalIgnoreCase));
    }
}
