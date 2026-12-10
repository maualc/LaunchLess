using LaunchLess.Desktop.Models.Emulation;

namespace LaunchLess.Desktop.Services.Emulation;

public sealed record DuckStationCapabilities(
    bool SupportsLiveUdpOverlay,
    string InEmulatorMenuHint,
    bool SupportsBiosVerification,
    bool SupportsMultiDiscM3u,
    bool SupportsDirectSaveStateResume,
    bool SupportsLayeredConfigSync,
    bool DeclaresSharedMemoryCards);

public sealed record DuckStationReadinessReport(
    bool ExecutablePresent,
    bool HasVerifiedPs1Bios,
    int MissingRequiredBiosCount,
    bool IsMultiDiscPlaylist,
    IReadOnlyList<string> MissingPlaylistDiscs,
    string? SettingsIniPath,
    IReadOnlyList<EmulatorSaveStateEntry> AssignedSaveStates,
    IReadOnlyList<SharedSaveTargetNotice> SharedMemoryCards,
    DuckStationCapabilities Capabilities)
{
    public bool IsReadyToLaunch => ExecutablePresent && HasVerifiedPs1Bios && MissingPlaylistDiscs.Count == 0;
}

/// <summary>
/// Dedicated PlayStation 1 emulator adapter for DuckStation (Windows and Linux): validates PS1 BIOS files,
/// multi-disc <c>.m3u</c> playlists, <c>settings.ini</c> config sync, shared <c>.mcd/.mcr</c> memory cards,
/// DUCC save states, and <c>-resume-state</c> launch arguments while transparently reporting in-emulator menu boundaries.
/// </summary>
public static class DuckStationAdapterService
{
    public static DuckStationCapabilities Capabilities { get; } = new(
        SupportsLiveUdpOverlay: false,
        InEmulatorMenuHint: "Abre el menú de pausa de DuckStation (Esc o L3+R3) para pausa, cambio de disco y ajustes en partida.",
        SupportsBiosVerification: true,
        SupportsMultiDiscM3u: true,
        SupportsDirectSaveStateResume: true,
        SupportsLayeredConfigSync: true,
        DeclaresSharedMemoryCards: true);

    public static bool IsDuckStationProfile(EmulatorProfile? profile) =>
        profile is not null && (
            string.Equals(profile.PresetKey, "duckstation", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileNameWithoutExtension(profile.ExecutablePath ?? "").Contains("duckstation", StringComparison.OrdinalIgnoreCase));

    public static DuckStationReadinessReport InspectReadiness(EmulatorProfile profile, string romOrPlaylistPath)
    {
        var exePresent = !string.IsNullOrWhiteSpace(profile.ExecutablePath) && File.Exists(profile.ExecutablePath);
        var biosVerifier = new BiosVerificationService();
        var biosEntries = biosVerifier.VerifySystem("ps1", [profile]);
        var hasAnyVerifiedPs1Bios = biosEntries.Any(b => b.Status == BiosVerificationStatus.Verified);
        var missingReq = hasAnyVerifiedPs1Bios ? 0 : Math.Max(1, biosEntries.Count(b => !b.Requirement.IsOptional && b.Status != BiosVerificationStatus.Verified));

        var isM3u = !string.IsNullOrWhiteSpace(romOrPlaylistPath)
            && Path.GetExtension(romOrPlaylistPath).Equals(".m3u", StringComparison.OrdinalIgnoreCase);
        var missingDiscs = new List<string>();
        if (isM3u && File.Exists(romOrPlaylistPath))
        {
            var baseDir = Path.GetDirectoryName(Path.GetFullPath(romOrPlaylistPath)) ?? "";
            foreach (var rawLine in File.ReadAllLines(romOrPlaylistPath))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;
                var discPath = Path.IsPathRooted(line) ? line : Path.GetFullPath(Path.Combine(baseDir, line));
                if (!File.Exists(discPath)) missingDiscs.Add(line);
            }
        }

        var settingsIni = EmulatorConfigSyncService.ResolveConfigFilePath(profile);
        var detailed = !string.IsNullOrWhiteSpace(romOrPlaylistPath)
            ? EmulatorSaveManagerService.ScanSaveStatesDetailed(profile, romOrPlaylistPath)
            : new DetailedSaveStateScanResult([], [], EmulatorSaveManagerService.DiscoverSharedMemoryCards(profile));

        return new DuckStationReadinessReport(
            exePresent,
            hasAnyVerifiedPs1Bios,
            missingReq,
            isM3u,
            missingDiscs,
            settingsIni,
            detailed.Assigned,
            detailed.SharedTargets,
            Capabilities);
    }

    public static IReadOnlyList<string> BuildLaunchArguments(
        EmulatorProfile profile,
        string romOrPlaylistPath,
        EmulatorSaveStateEntry? resumeState = null)
    {
        if (resumeState is not null)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "ResumeStates");
            if (EmulatorSaveManagerService.BuildResumeLaunchArguments(profile, romOrPlaylistPath, resumeState, tempDir) is { } resumeArgs)
                return resumeArgs;
        }
        return LaunchArguments.ForRom(profile.ArgumentsTemplate, romOrPlaylistPath);
    }
}
