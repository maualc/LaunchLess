using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

public static class EmulationSystemCatalog
{
    private static readonly IReadOnlyList<EmulationSystemDefinition> BuiltIn =
    [
        // Original 20 systems (keys, RA IDs and extensions preserved for full backwards compatibility)
        new("nes", "NES", "NES", 7, [".nes", ".unf", ".unif", ".fds", ".zip", ".7z"], ["mesen", "fceumm", "nestopia", "quicknes"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "iNES / NES 2.0 (cabecera de 16 bytes omitida)", Family: EmulationSystemFamily.CartridgeConsole),
        new("snes", "Super Nintendo", "SNES", 3, [".sfc", ".smc", ".swc", ".fig", ".zip", ".7z"], ["snes9x", "bsnes", "mesen-s"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "ROM SNES (cabecera SMC de 512 bytes omitida)", Family: EmulationSystemFamily.CartridgeConsole),
        new("n64", "Nintendo 64", "N64", 2, [".z64", ".v64", ".n64", ".zip", ".7z"], ["mupen64plus_next", "parallel_n64"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "Normalizado a big-endian (.z64/.v64/.n64)", Family: EmulationSystemFamily.CartridgeConsole),
        new("gb", "Game Boy", "GB", 4, [".gb", ".zip", ".7z"], ["gambatte", "sameboy", "mgba", "gearboy"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.Handheld),
        new("gbc", "Game Boy Color", "GBC", 6, [".gbc", ".gb", ".zip", ".7z"], ["gambatte", "sameboy", "mgba"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.Handheld),
        new("gba", "Game Boy Advance", "GBA", 5, [".gba", ".zip", ".7z"], ["mgba", "vba_next", "vbam", "gpsp"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.Handheld),
        new("nds", "Nintendo DS", "NDS", 18, [".nds", ".dsi", ".zip", ".7z"], ["melonds", "melondsds", "desmume"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "Cabecera NDS + ARM9 + ARM7 + banner (rc_hash_nds)", Family: EmulationSystemFamily.Handheld),
        new("megadrive", "Mega Drive / Genesis", "MD", 1, [".md", ".gen", ".smd", ".bin", ".zip", ".7z"], ["genesis_plus_gx", "picodrive", "blastem"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("mastersystem", "Master System", "SMS", 11, [".sms", ".zip", ".7z"], ["genesis_plus_gx", "picodrive", "smsplus", "gearsystem"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 rcheevos (cabecera de 512 bytes omitida)", Family: EmulationSystemFamily.CartridgeConsole),
        new("gamegear", "Game Gear", "GG", 15, [".gg", ".zip", ".7z"], ["genesis_plus_gx", "gearsystem", "picodrive"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.Handheld),
        new("pcengine", "PC Engine / TurboGrafx-16", "PCE", 8, [".pce", ".zip", ".7z"], ["mednafen_pce", "mednafen_pce_fast"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 rcheevos (cabecera de 512 bytes omitida)", Family: EmulationSystemFamily.CartridgeConsole),
        new("atari2600", "Atari 2600", "2600", 25, [".a26", ".bin", ".zip", ".7z"], ["stella", "stella2014"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("ps1", "PlayStation", "PS1", 12, [".m3u", ".cue", ".chd", ".iso", ".pbp"], ["swanstation", "beetle_psx_hw", "beetle_psx", "pcsx_rearmed"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "ISO-9660 + ejecutable PS-X (.cue/.iso/.chd CDZL)", Family: EmulationSystemFamily.OpticalConsole),
        new("psp", "PlayStation Portable", "PSP", 41, [".iso", ".cso", ".chd", ".pbp"], ["ppsspp"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "ISO-9660 PARAM.SFO + EBOOT.BIN (.iso/.cso/.chd)", Family: EmulationSystemFamily.Handheld),
        new("ps2", "PlayStation 2", "PS2", 21, [".iso", ".chd", ".gz", ".bin", ".cue"], ["pcsx2", "lrps2"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "ISO-9660 SYSTEM.CNF + ELF BOOT2 (.iso/.cue/.chd)", Family: EmulationSystemFamily.OpticalConsole),
        new("gamecube", "GameCube", "GC", 16, [".iso", ".gcm", ".rvz", ".gcz", ".ciso", ".m3u"], ["dolphin"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "Cabecera GC + apploader + main.dol (.iso/.gcm)", Family: EmulationSystemFamily.OpticalConsole),
        new("dreamcast", "Dreamcast", "DC", 40, [".chd", ".gdi", ".cdi", ".m3u"], ["flycast"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "IP.BIN + 1ST_READ.BIN (.gdi/.chd)", Family: EmulationSystemFamily.OpticalConsole),
        new("saturn", "Sega Saturn", "SAT", 39, [".m3u", ".cue", ".chd", ".iso"], ["mednafen_saturn", "kronos", "yabause"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "Cabecera SEGA SEGASATURN 512 bytes (.cue/.iso/.chd)", Family: EmulationSystemFamily.OpticalConsole),
        new("segacd", "Sega CD", "SCD", 9, [".m3u", ".cue", ".chd", ".iso"], ["genesis_plus_gx", "picodrive"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "Cabecera SEGADISCSYSTEM 512 bytes (.cue/.iso/.chd)", Family: EmulationSystemFamily.OpticalConsole),
        new("n3ds", "Nintendo 3DS", "3DS", 62, [".3ds", ".cci", ".cxi", ".cia"], ["citra", "azahar"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "NCSD/NCCH cabecera + ExHeader + ExeFS (rc_hash_3ds)", Family: EmulationSystemFamily.Handheld),

        // Expanded classic, arcade, home computer & open fantasy systems (Phase E1)
        new("wii", "Wii", "Wii", 19, [".wbfs", ".rvz", ".iso", ".gcz", ".ciso", ".wad"], ["dolphin"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "Cabecera Wii + apploader + main.dol (.iso/.rvz/.wbfs)", Family: EmulationSystemFamily.OpticalConsole),
        new("wiiu", "Wii U", "WiiU", 0, [".wua", ".wux", ".wud", ".rpx"], [],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático (.wua/.wux/.rpx)", Family: EmulationSystemFamily.OpticalConsole),
        new("ps3", "PlayStation 3", "PS3", 0, [".iso", ".pkg", ".bin", ".sfb"], [],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático para RPCS3", Family: EmulationSystemFamily.OpticalConsole),
        new("psvita", "PlayStation Vita", "Vita", 0, [".vpk", ".zip"], [],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático para Vita3K", Family: EmulationSystemFamily.Handheld),
        new("xbox", "Xbox", "Xbox", 0, [".xiso", ".iso"], [],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático para Xemu (.xiso/.iso)", Family: EmulationSystemFamily.OpticalConsole),
        new("xbox360", "Xbox 360", "X360", 0, [".iso", ".xex", ".zar"], [],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático para Xenia", Family: EmulationSystemFamily.OpticalConsole),
        new("arcade", "Arcade (MAME / FBNeo)", "ARC", 27, [".zip", ".7z", ".chd"], ["fbneo", "mame", "mame2003_plus"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 del nombre de ROM sin extensión (rc_hash_arcade)", Family: EmulationSystemFamily.Arcade),
        new("neogeo", "Neo Geo", "NG", 27, [".zip", ".7z", ".neo"], ["fbneo", "mame"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 del nombre de ROM sin extensión (rc_hash_arcade)", Family: EmulationSystemFamily.Arcade),
        new("ngpc", "Neo Geo Pocket Color", "NGPC", 14, [".ngc", ".ngp", ".zip", ".7z"], ["mednafen_ngp", "race"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.Handheld),
        new("wonderswan", "WonderSwan", "WS", 53, [".ws", ".wsc", ".zip", ".7z"], ["mednafen_wswan"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.Handheld),
        new("virtualboy", "Virtual Boy", "VB", 28, [".vb", ".vboy", ".zip", ".7z"], ["mednafen_vb"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.Handheld),
        new("atari5200", "Atari 5200", "5200", 50, [".a52", ".bin", ".zip", ".7z"], ["a5200", "atari800"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("atari7800", "Atari 7800", "7800", 51, [".a78", ".bin", ".zip", ".7z"], ["prosystem"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 rcheevos (cabecera A78 de 128 bytes omitida)", Family: EmulationSystemFamily.CartridgeConsole),
        new("atarilynx", "Atari Lynx", "Lynx", 13, [".lnx", ".o", ".zip", ".7z"], ["handy", "mednafen_lynx"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 rcheevos (cabecera LYNX de 64 bytes omitida)", Family: EmulationSystemFamily.Handheld),
        new("atarijaguar", "Atari Jaguar", "Jag", 17, [".j64", ".jag", ".rom", ".zip", ".7z"], ["virtualjaguar", "bigpemu"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("sega32x", "Sega 32X", "32X", 10, [".32x", ".md", ".bin", ".zip", ".7z"], ["picodrive"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("sg1000", "SG-1000", "SG1K", 33, [".sg", ".sc", ".zip", ".7z"], ["genesis_plus_gx", "gearsystem", "bluemsx"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("pcenginecd", "PC Engine CD", "PCECD", 76, [".m3u", ".cue", ".chd", ".iso"], ["mednafen_pce", "mednafen_pce_fast"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "Sector de arranque + programa IPL PCE CD (.cue/.iso/.chd)", Family: EmulationSystemFamily.OpticalConsole),
        new("3do", "3DO", "3DO", 43, [".chd", ".cue", ".iso", ".m3u"], ["opera"],
            SupportsOpticalDiscs: true, SupportsPureCSharpHash: true, HashNotes: "Volumen Opera + LaunchMe 3DO (.cue/.iso/.chd)", Family: EmulationSystemFamily.OpticalConsole),
        new("colecovision", "ColecoVision", "CV", 44, [".col", ".rom", ".zip", ".7z"], ["bluemsx", "gearcoleco"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("intellivision", "Intellivision", "INTV", 45, [".int", ".bin", ".rom", ".zip", ".7z"], ["freeintv"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("vectrex", "Vectrex", "VEC", 46, [".vec", ".gam", ".zip", ".7z"], ["vecx"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.CartridgeConsole),
        new("msx", "MSX / MSX2", "MSX", 29, [".rom", ".mx1", ".mx2", ".dsk", ".cas", ".zip", ".7z"], ["bluemsx", "fmsx"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos", Family: EmulationSystemFamily.HomeComputer),
        new("c64", "Commodore 64", "C64", 0, [".d64", ".t64", ".prg", ".crt", ".tap", ".zip"], ["vice_x64", "vice_x64sc"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático para VICE / RetroArch", Family: EmulationSystemFamily.HomeComputer),
        new("amiga", "Amiga", "Amiga", 0, [".adf", ".lha", ".ipf", ".hdf", ".m3u", ".zip"], ["puae", "puae2021"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático para FS-UAE / PUAE", Family: EmulationSystemFamily.HomeComputer),
        new("zxspectrum", "ZX Spectrum", "ZXS", 59, [".tzx", ".tap", ".z80", ".sna", ".dsk", ".trd", ".zip", ".7z"], ["fuse"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos para cintas y snapshots ZX Spectrum", Family: EmulationSystemFamily.HomeComputer),
        new("amstradcpc", "Amstrad CPC", "CPC", 37, [".dsk", ".cdt", ".sna", ".cpr", ".zip", ".7z"], ["cap32", "crocods"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos para discos/cintas Amstrad CPC", Family: EmulationSystemFamily.HomeComputer),
        new("dos", "MS-DOS", "DOS", 0, [".dosz", ".zip", ".conf", ".exe", ".com", ".bat"], ["dosbox_pure", "dosbox_core"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: false, HashNotes: "Escaneo automático para DOSBox-X / DOSBox Pure", Family: EmulationSystemFamily.HomeComputer),
        new("scummvm", "ScummVM", "ScummVM", 0, [".scummvm"], ["scummvm"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: false, HashNotes: "Archivos de lanzamiento .scummvm", Family: EmulationSystemFamily.HomeComputer),
        new("pico8", "PICO-8", "PICO-8", 0, [".p8", ".png"], ["fake08"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: false, HashNotes: "Cartuchos abiertos .p8 y .p8.png", Family: EmulationSystemFamily.FantasyConsole),
        new("tic80", "TIC-80", "TIC-80", 0, [".tic"], ["tic80"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: false, HashNotes: "Cartuchos abiertos .tic", Family: EmulationSystemFamily.FantasyConsole),
        new("wasm4", "WASM-4", "WASM-4", 72, [".wasm", ".zip"], ["wasm4"],
            SupportsOpticalDiscs: false, SupportsPureCSharpHash: true, HashNotes: "MD5 directo rcheevos para cartuchos abiertos .wasm", Family: EmulationSystemFamily.FantasyConsole)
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
        [".a52"] = "atari5200",
        [".a78"] = "atari7800",
        [".lnx"] = "atarilynx",
        [".j64"] = "atarijaguar",
        [".jag"] = "atarijaguar",
        [".32x"] = "sega32x",
        [".sg"] = "sg1000",
        [".ngc"] = "ngpc",
        [".ngp"] = "ngpc",
        [".ws"] = "wonderswan",
        [".wsc"] = "wonderswan",
        [".vb"] = "virtualboy",
        [".vboy"] = "virtualboy",
        [".col"] = "colecovision",
        [".int"] = "intellivision",
        [".vec"] = "vectrex",
        [".mx1"] = "msx",
        [".mx2"] = "msx",
        [".d64"] = "c64",
        [".t64"] = "c64",
        [".adf"] = "amiga",
        [".tzx"] = "zxspectrum",
        [".z80"] = "zxspectrum",
        [".cdt"] = "amstradcpc",
        [".cpr"] = "amstradcpc",
        [".dosz"] = "dos",
        [".scummvm"] = "scummvm",
        [".p8"] = "pico8",
        [".tic"] = "tic80",
        [".wasm"] = "wasm4",
        [".wbfs"] = "wii",
        [".wua"] = "wiiu",
        [".wux"] = "wiiu",
        [".wud"] = "wiiu",
        [".rpx"] = "wiiu",
        [".xiso"] = "xbox",
        [".xex"] = "xbox360",
        [".vpk"] = "psvita",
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

        if (!string.IsNullOrWhiteSpace(ext)
            && !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".7z", StringComparison.OrdinalIgnoreCase)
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
                             && !ext.Equals(".7z", StringComparison.OrdinalIgnoreCase)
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
