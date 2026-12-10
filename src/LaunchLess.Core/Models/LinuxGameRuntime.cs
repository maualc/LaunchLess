namespace LaunchLess.Desktop.Models;

public enum LinuxRuntimeKind { Auto, Native, Proton, Steam, Emulator, Flatpak }

public sealed record LinuxGameRuntime(
    LinuxRuntimeKind Kind = LinuxRuntimeKind.Auto,
    string? ProtonRuntimeId = null,
    string? WinePrefixPath = null,
    bool? UseGameMode = null,
    bool? UseMangoHud = null,
    bool? UseGamescope = null,
    string GamescopeArgs = "",
    bool? PreferDedicatedGpu = null,
    IReadOnlyList<GameLaunchEnvironmentEntry>? EnvironmentOverrides = null)
{
    private static readonly HashSet<string> SupportedEnvironment = new(StringComparer.Ordinal)
    {
        "DXVK_HUD", "DXVK_ASYNC", "PROTON_ENABLE_WAYLAND", "PROTON_ENABLE_HDR", "PROTON_ENABLE_NVAPI",
        "PROTON_NO_ESYNC", "PROTON_NO_FSYNC", "PROTON_NO_NTSYNC", "WINEDEBUG", "WINEDLLOVERRIDES"
    };

    public IReadOnlyList<GameLaunchEnvironmentEntry> GetValidatedEnvironment()
    {
        var overrides = EnvironmentOverrides ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in overrides)
        {
            if (!SupportedEnvironment.Contains(entry.Key) || !seen.Add(entry.Key)
                || entry.Value.Length > 4096 || entry.Value.Contains('\0'))
                throw new ArgumentException($"Unsupported or invalid Linux launch setting '{entry.Key}'.");
        }
        return overrides;
    }
}
