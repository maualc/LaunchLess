namespace LaunchLess.Desktop.Services.Emulation;

public enum EmulationEvidenceLevel
{
    Planned,
    Synthetic,
    RealHardware
}

public sealed record EmulationSupportEntry(
    string OperatingSystem,
    string EmulatorKey,
    string DisplayName,
    string ScopeSummary,
    bool LiveOverlayActions,
    bool ReversibleShaders,
    bool LayeredConfig,
    bool BiosVerification,
    bool MultiDiscM3u,
    bool DirectStateResume,
    EmulationEvidenceLevel EvidenceLevel,
    string Notes);

/// <summary>
/// Transparent capability and evidence matrix by OS and emulator engine, separating synthetic test coverage
/// from real-hardware validation so the UI never over-promises unsupported actions.
/// </summary>
public static class EmulationSupportMatrix
{
    public static IReadOnlyList<EmulationSupportEntry> Entries { get; } =
    [
        new("Windows", "retroarch", "RetroArch", "SNES / GBA / PS1 / multi-core",
            LiveOverlayActions: true, ReversibleShaders: true, LayeredConfig: true,
            BiosVerification: true, MultiDiscM3u: true, DirectStateResume: true,
            EmulationEvidenceLevel.Synthetic,
            "UDP localhost vinculado a PID + Hardcore guard + overrides reversibles por core/juego."),
        new("Windows", "duckstation", "DuckStation", "PlayStation 1 (BIOS + .m3u + DUCC)",
            LiveOverlayActions: false, ReversibleShaders: false, LayeredConfig: true,
            BiosVerification: true, MultiDiscM3u: true, DirectStateResume: true,
            EmulationEvidenceLevel.Synthetic,
            "Acciones en partida desde el menú de DuckStation; arranque con -resume-state y aviso de memory cards .mcd."),
        new("Windows", "pcsx2", "PCSX2", "PlayStation 2",
            LiveOverlayActions: false, ReversibleShaders: false, LayeredConfig: true,
            BiosVerification: true, MultiDiscM3u: false, DirectStateResume: false,
            EmulationEvidenceLevel.Synthetic,
            "Verificación BIOS, settings INI con copia .bak y detección de estados .p2s / tarjetas .ps2."),
        new("Windows", "dolphin", "Dolphin", "GameCube / Wii",
            LiveOverlayActions: false, ReversibleShaders: false, LayeredConfig: true,
            BiosVerification: false, MultiDiscM3u: false, DirectStateResume: false,
            EmulationEvidenceLevel.Synthetic,
            "Sync INI de RetroAchievements y aviso de tarjetas compartidas MemoryCard*.raw."),
        new("Windows", "ppsspp", "PPSSPP", "PlayStation Portable",
            LiveOverlayActions: false, ReversibleShaders: false, LayeredConfig: true,
            BiosVerification: false, MultiDiscM3u: false, DirectStateResume: false,
            EmulationEvidenceLevel.Synthetic,
            "Sync ppsspp.ini reversible y escaneo de estados .ppst."),
        new("Linux", "retroarch", "RetroArch (Linux)", "Native / Flatpak · multi-core",
            LiveOverlayActions: true, ReversibleShaders: true, LayeredConfig: true,
            BiosVerification: true, MultiDiscM3u: true, DirectStateResume: true,
            EmulationEvidenceLevel.Synthetic,
            "UDP localhost verificado por /proc/net/udp + /proc/<pid>/fd, Hardcore guard, shaders reversibles, BIOS y estados en Avalonia."),
        new("Linux", "duckstation", "DuckStation (Linux)", "Native / Flatpak · PlayStation 1",
            LiveOverlayActions: false, ReversibleShaders: false, LayeredConfig: true,
            BiosVerification: true, MultiDiscM3u: true, DirectStateResume: true,
            EmulationEvidenceLevel.Synthetic,
            "Validación PS1 BIOS, .m3u, estados DUCC y tarjetas compartidas; acciones en partida desde DuckStation.")
    ];

    public static IReadOnlyList<EmulationSupportEntry> ForOperatingSystem(string os) =>
        Entries.Where(e => string.Equals(e.OperatingSystem, os, StringComparison.OrdinalIgnoreCase)).ToArray();
}
