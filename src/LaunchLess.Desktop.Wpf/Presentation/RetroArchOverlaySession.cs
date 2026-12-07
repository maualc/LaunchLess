using LaunchLess.Desktop.Services;
using LaunchLess.Desktop.Services.Emulation;
using System.Runtime.InteropServices;

namespace LaunchLess.Desktop.Presentation;

internal sealed class RetroArchOverlaySession(EmulatedLaunchEvidence launch, Func<bool> isActive)
{
    private const int DefaultPort = 55355;
    private const int AddressFamilyIpv4 = 2;
    private const uint InsufficientBuffer = 122;
    public bool HasDiscPlaylist => Path.GetExtension(launch.ContentPath).Equals(".m3u", StringComparison.OrdinalIgnoreCase);
    public string ContentName => Path.GetFileName(launch.ContentPath);
    public string RomStem => Path.GetFileNameWithoutExtension(launch.ContentPath);
    public string? CoreFolderName => ResolveCoreFolderName();
    public IReadOnlyList<RetroArchShaderPreset> DiscoverShaders() =>
        RetroArchShaderCatalogService.DiscoverInstalledShaders(launch.ExecutablePath, maxResults: 80);

    public IReadOnlyList<RetroArchBezelOption> DiscoverBezels() =>
        RetroArchShaderCatalogService.DiscoverAvailableBezels(
            appBaseDir: AppContext.BaseDirectory,
            userBezelsDir: Path.Combine(Path.GetDirectoryName(launch.ExecutablePath) ?? "", "overlays"));

    public async Task<string?> SaveSystemShaderOverrideAsync(RetroArchShaderPreset shader, CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return null;
        return await RetroArchShaderCatalogService.WriteSystemOverrideAsync(
            launch.ExecutablePath, core, shader.FullPath, null, ct).ConfigureAwait(false);
    }

    public async Task<bool> RevertSystemShaderOverrideAsync(CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return false;
        return await RetroArchShaderCatalogService.RevertSystemOverrideAsync(
            launch.ExecutablePath, core, expectedFingerprint: null, ct: ct).ConfigureAwait(false);
    }

    public async Task<string?> SaveBezelOverrideAsync(RetroArchBezelOption bezel, bool perSystem, CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return null;
        var cfgDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "Bezels");
        var cfgPath = await RetroArchShaderCatalogService.EnsureBezelOverlayCfgAsync(bezel.FullPath, cfgDir, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(cfgPath)) return null;

        return perSystem
            ? await RetroArchShaderCatalogService.WriteSystemOverrideAsync(launch.ExecutablePath, core, null, cfgPath, ct).ConfigureAwait(false)
            : await RetroArchShaderCatalogService.WriteGameOverrideAsync(launch.ExecutablePath, core, RomStem, null, cfgPath, ct).ConfigureAwait(false);
    }

    public string? ResolveConfigPath()
    {
        var args = launch.Arguments;
        if (args.Any(arg => arg == "--appendconfig" || arg.StartsWith("--appendconfig=", StringComparison.Ordinal)))
            return null;
        var path = Path.Combine(Path.GetDirectoryName(launch.ExecutablePath)!, "retroarch.cfg");
        if (!File.Exists(path))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RetroArch", "retroarch.cfg");
        for (var index = 0; index < args.Count; index++)
        {
            if (args[index] is ("-c" or "--config") && index + 1 < args.Count)
                path = Path.GetFullPath(args[++index], launch.WorkingDirectory);
            else if (args[index].StartsWith("--config=", StringComparison.Ordinal))
                path = Path.GetFullPath(args[index]["--config=".Length..], launch.WorkingDirectory);
        }
        return path;
    }

    public RetroArchHardcoreMode ReadHardcoreMode() =>
        RetroArchUdpClient.ReadHardcoreModeFromConfig(ResolveConfigPath());

    public RetroArchShaderOverrideSnapshot? ReadActiveShaderOverride()
    {
        if (CoreFolderName is not { } core) return null;
        return RetroArchShaderCatalogService.ReadGameOverride(launch.ExecutablePath, core, RomStem);
    }

    public async Task<string?> SaveReversibleShaderOverrideAsync(RetroArchShaderPreset shader, string? expectedFingerprint, CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return null;
        return await RetroArchShaderCatalogService.WriteGameOverrideAsync(
            launch.ExecutablePath, core, RomStem, shader.FullPath, null, ct, expectedFingerprint).ConfigureAwait(false);
    }

    public async Task<bool> RevertSavedShaderOverrideAsync(string? expectedFingerprint, CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return false;
        return await RetroArchShaderCatalogService.RevertGameOverrideAsync(
            launch.ExecutablePath, core, RomStem, expectedFingerprint, ct).ConfigureAwait(false);
    }

    public Task<RetroArchUdpResult> RevertShaderAsync(int port, string? previousPresetPath, CancellationToken ct) =>
        new RetroArchUdpClient(port).RevertSessionShaderAsync(previousPresetPath, launch.ContentPath, () => OwnsEndpoint(port), ct);

    private string? ResolveCoreFolderName()
    {
        var args = launch.Arguments;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is ("-L" or "--libretro") && i + 1 < args.Count)
            {
                var stem = Path.GetFileNameWithoutExtension(args[i + 1]);
                return stem.EndsWith("_libretro", StringComparison.OrdinalIgnoreCase)
                    ? stem[..^"_libretro".Length]
                    : stem;
            }
        }
        return null;
    }

    public static RetroArchOverlaySession? Create(GameLaunchSnapshot launch, GameLaunchService launcher)
    {
        if (launch.Emulation is not { } emulation || launch.Process is not { } process
            || emulation.ProcessId != process.ProcessId
            || !string.Equals(emulation.ExecutablePath, process.ExecutablePath, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileNameWithoutExtension(emulation.ExecutablePath).Equals("retroarch", StringComparison.OrdinalIgnoreCase))
            return null;

        return new RetroArchOverlaySession(emulation, () => launcher.IsActiveLaunchProcess(launch.LaunchId, process));
    }

    public int ReadCommandPort()
    {
        var args = launch.Arguments;
        if (args.Any(arg => arg == "--appendconfig" || arg.StartsWith("--appendconfig=", StringComparison.Ordinal)))
            return 0;
        var path = Path.Combine(Path.GetDirectoryName(launch.ExecutablePath)!, "retroarch.cfg");
        if (!File.Exists(path))
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RetroArch", "retroarch.cfg");
        for (var index = 0; index < args.Count; index++)
        {
            if (args[index] is ("-c" or "--config") && index + 1 < args.Count)
                path = Path.GetFullPath(args[++index], launch.WorkingDirectory);
            else if (args[index].StartsWith("--config=", StringComparison.Ordinal))
                path = Path.GetFullPath(args[index]["--config=".Length..], launch.WorkingDirectory);
        }

        try
        {
            var settings = File.ReadAllLines(path);
            if (settings.Any(line => line.TrimStart().StartsWith("#include", StringComparison.OrdinalIgnoreCase)))
                return 0;
            if (!string.Equals(EmulatorConfigSyncService.ReadRetroArchCfgValue(settings, "network_cmd_enable"), "true", StringComparison.OrdinalIgnoreCase))
                return 0;
            return int.TryParse(EmulatorConfigSyncService.ReadRetroArchCfgValue(settings, "network_cmd_port"), out var port)
                ? (port is >= 1024 and <= 65535 ? port : 0) : DefaultPort;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public Task<RetroArchSessionStatus?> ReadStatusAsync(int port, CancellationToken ct) =>
        new RetroArchUdpClient(port).ReadSessionStatusAsync(launch.ContentPath, () => OwnsEndpoint(port), ct);

    public Task<RetroArchUdpResult> SendAsync(int port, RetroArchUdpCommand command, CancellationToken ct,
        RetroArchHardcoreMode hardcoreMode = RetroArchHardcoreMode.Unknown) =>
        new RetroArchUdpClient(port).SendSessionCommandAsync(command, launch.ContentPath, () => OwnsEndpoint(port), ct, hardcoreMode);

    public Task<RetroArchUdpResult> ApplyShaderAsync(int port, RetroArchShaderPreset shader, CancellationToken ct) =>
        new RetroArchUdpClient(port).ApplySessionShaderAsync(shader.FullPath, launch.ContentPath, () => OwnsEndpoint(port), ct);

    private bool OwnsEndpoint(int port)
    {
        if (port == 0 || !isActive()) return false;
        uint size = 0;
        // UDP_TABLE_OWNER_PID returns IPv4 addresses and ports in network byte order.
        if (GetExtendedUdpTable(nint.Zero, ref size, false, AddressFamilyIpv4, 1, 0) != InsufficientBuffer || size < sizeof(int))
            return false;
        var buffer = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            if (GetExtendedUdpTable(buffer, ref size, false, AddressFamilyIpv4, 1, 0) != 0) return false;
            var found = false;
            var rows = Marshal.ReadInt32(buffer);
            for (var index = 0; index < rows; index++)
            {
                var row = buffer + sizeof(int) + index * 3 * sizeof(int);
                var address = Marshal.ReadInt32(row);
                var localPort = System.Net.IPAddress.NetworkToHostOrder(Marshal.ReadInt16(row, sizeof(int)));
                if (unchecked((ushort)localPort) != port || address is not (0 or 0x0100007f)) continue;
                if (Marshal.ReadInt32(row, 2 * sizeof(int)) != launch.ProcessId) return false;
                found = true;
            }
            return found && isActive();
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedUdpTable(nint table, ref uint size, [MarshalAs(UnmanagedType.Bool)] bool order,
        int addressFamily, int tableClass, uint reserved);
}
