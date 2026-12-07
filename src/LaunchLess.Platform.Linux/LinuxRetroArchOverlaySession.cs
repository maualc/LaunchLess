using System.Globalization;
using System.Runtime.Versioning;
using LaunchLess.Desktop.Services.Emulation;

namespace LaunchLess.Platform.Linux;

public sealed record LinuxEmulatedLaunchContext(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string ContentPath,
    int RootProcessId,
    bool IsIsolated);

/// <summary>
/// Linux RetroArch live session controller backed by <c>/proc/net/udp</c> + <c>/proc/&lt;pid&gt;/fd</c>
/// socket-inode verification (no root or Windows APIs required). Supports localhost UDP commands,
/// RetroAchievements Hardcore config detection, and reversible per-core/game shader overrides.
/// </summary>
public sealed class LinuxRetroArchOverlaySession
{
    private const int DefaultPort = 55355;
    private readonly LinuxEmulatedLaunchContext _launch;
    private readonly Func<bool> _isActive;
    private readonly string _homeDirectory;

    public LinuxRetroArchOverlaySession(
        LinuxEmulatedLaunchContext launch,
        Func<bool> isActive,
        string? homeDirectory = null)
    {
        _launch = launch;
        _isActive = isActive;
        _homeDirectory = string.IsNullOrWhiteSpace(homeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : homeDirectory;
    }

    public bool HasDiscPlaylist => Path.GetExtension(_launch.ContentPath).Equals(".m3u", StringComparison.OrdinalIgnoreCase);
    public string ContentPath => _launch.ContentPath;
    public string ContentName => Path.GetFileName(_launch.ContentPath);
    public string RomStem => Path.GetFileNameWithoutExtension(_launch.ContentPath);
    public string? CoreFolderName => ResolveCoreFolderName();

    public static bool IsRetroArchLaunch(string? executablePath, IReadOnlyList<string>? arguments = null)
    {
        if (!string.IsNullOrWhiteSpace(executablePath)
            && Path.GetFileNameWithoutExtension(executablePath).Contains("retroarch", StringComparison.OrdinalIgnoreCase))
            return true;
        return arguments?.Any(arg => arg.Contains("org.libretro.RetroArch", StringComparison.OrdinalIgnoreCase)) == true;
    }

    public IReadOnlyList<RetroArchShaderPreset> DiscoverShaders()
    {
        var direct = RetroArchShaderCatalogService.DiscoverInstalledShaders(_launch.ExecutablePath, maxResults: 80);
        if (direct.Count > 0) return direct;

        // Linux native & Flatpak standard RetroArch shader roots
        string[] candidateConfigDirs =
        [
            Path.Combine(_homeDirectory, ".config", "retroarch"),
            Path.Combine(_homeDirectory, ".var", "app", "org.libretro.RetroArch", "config", "retroarch"),
            "/usr/share/libretro"
        ];
        foreach (var dir in candidateConfigDirs)
        {
            var probeExe = Path.Combine(dir, "retroarch");
            var found = RetroArchShaderCatalogService.DiscoverInstalledShaders(probeExe, maxResults: 80);
            if (found.Count > 0) return found;
        }
        return [];
    }

    public IReadOnlyList<RetroArchBezelOption> DiscoverBezels() =>
        RetroArchShaderCatalogService.DiscoverAvailableBezels(
            appBaseDir: AppContext.BaseDirectory,
            userBezelsDir: Path.Combine(Path.GetDirectoryName(ResolveConfigBaseExecutable()) ?? "", "overlays"));

    public async Task<string?> SaveSystemShaderOverrideAsync(RetroArchShaderPreset shader, CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return null;
        return await RetroArchShaderCatalogService.WriteSystemOverrideAsync(
            ResolveConfigBaseExecutable(), core, shader.FullPath, null, ct).ConfigureAwait(false);
    }

    public async Task<bool> RevertSystemShaderOverrideAsync(CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return false;
        return await RetroArchShaderCatalogService.RevertSystemOverrideAsync(
            ResolveConfigBaseExecutable(), core, expectedFingerprint: null, ct: ct).ConfigureAwait(false);
    }

    public async Task<string?> SaveBezelOverrideAsync(RetroArchBezelOption bezel, bool perSystem, CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return null;
        var cfgDir = Path.Combine(Path.GetTempPath(), "LaunchLess", "Bezels");
        var cfgPath = await RetroArchShaderCatalogService.EnsureBezelOverlayCfgAsync(bezel.FullPath, cfgDir, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(cfgPath)) return null;

        return perSystem
            ? await RetroArchShaderCatalogService.WriteSystemOverrideAsync(ResolveConfigBaseExecutable(), core, null, cfgPath, ct).ConfigureAwait(false)
            : await RetroArchShaderCatalogService.WriteGameOverrideAsync(ResolveConfigBaseExecutable(), core, RomStem, null, cfgPath, ct).ConfigureAwait(false);
    }

    public string? ResolveConfigPath()
    {
        var args = _launch.Arguments;
        if (args.Any(arg => arg == "--appendconfig" || arg.StartsWith("--appendconfig=", StringComparison.Ordinal)))
            return null;

        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is ("-c" or "--config") && i + 1 < args.Count)
                return Path.GetFullPath(args[i + 1], _launch.WorkingDirectory);
            if (args[i].StartsWith("--config=", StringComparison.Ordinal))
                return Path.GetFullPath(args[i]["--config=".Length..], _launch.WorkingDirectory);
        }

        string[] candidates =
        [
            Path.Combine(Path.GetDirectoryName(_launch.ExecutablePath) ?? "", "retroarch.cfg"),
            Path.Combine(_homeDirectory, ".config", "retroarch", "retroarch.cfg"),
            Path.Combine(_homeDirectory, ".var", "app", "org.libretro.RetroArch", "config", "retroarch", "retroarch.cfg")
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    public int ReadCommandPort()
    {
        var path = ResolveConfigPath();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return 0;
        try
        {
            var settings = File.ReadAllLines(path);
            if (settings.Any(line => line.TrimStart().StartsWith("#include", StringComparison.OrdinalIgnoreCase)))
                return 0;
            if (!string.Equals(EmulatorConfigSyncService.ReadRetroArchCfgValue(settings, "network_cmd_enable"), "true", StringComparison.OrdinalIgnoreCase))
                return 0;
            return int.TryParse(EmulatorConfigSyncService.ReadRetroArchCfgValue(settings, "network_cmd_port"), out var port)
                ? (port is >= 1024 and <= 65535 ? port : 0)
                : DefaultPort;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    public RetroArchHardcoreMode ReadHardcoreMode() =>
        RetroArchUdpClient.ReadHardcoreModeFromConfig(ResolveConfigPath());

    public RetroArchShaderOverrideSnapshot? ReadActiveShaderOverride()
    {
        if (CoreFolderName is not { } core) return null;
        var baseExe = ResolveConfigBaseExecutable();
        return RetroArchShaderCatalogService.ReadGameOverride(baseExe, core, RomStem);
    }

    public async Task<string?> SaveReversibleShaderOverrideAsync(RetroArchShaderPreset shader, string? expectedFingerprint, CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return null;
        return await RetroArchShaderCatalogService.WriteGameOverrideAsync(
            ResolveConfigBaseExecutable(), core, RomStem, shader.FullPath, null, ct, expectedFingerprint).ConfigureAwait(false);
    }

    public async Task<bool> RevertSavedShaderOverrideAsync(string? expectedFingerprint, CancellationToken ct)
    {
        if (CoreFolderName is not { } core) return false;
        return await RetroArchShaderCatalogService.RevertGameOverrideAsync(
            ResolveConfigBaseExecutable(), core, RomStem, expectedFingerprint, ct).ConfigureAwait(false);
    }

    [SupportedOSPlatform("linux")]
    public Task<RetroArchSessionStatus?> ReadStatusAsync(int port, CancellationToken ct) =>
        new RetroArchUdpClient(port).ReadSessionStatusAsync(_launch.ContentPath, () => OwnsEndpoint(port), ct);

    [SupportedOSPlatform("linux")]
    public Task<RetroArchUdpResult> SendAsync(int port, RetroArchUdpCommand command, CancellationToken ct,
        RetroArchHardcoreMode hardcoreMode = RetroArchHardcoreMode.Unknown) =>
        new RetroArchUdpClient(port).SendSessionCommandAsync(command, _launch.ContentPath, () => OwnsEndpoint(port), ct, hardcoreMode);

    [SupportedOSPlatform("linux")]
    public Task<RetroArchUdpResult> ApplyShaderAsync(int port, RetroArchShaderPreset shader, CancellationToken ct) =>
        new RetroArchUdpClient(port).ApplySessionShaderAsync(shader.FullPath, _launch.ContentPath, () => OwnsEndpoint(port), ct);

    [SupportedOSPlatform("linux")]
    public Task<RetroArchUdpResult> RevertShaderAsync(int port, string? previousPresetPath, CancellationToken ct) =>
        new RetroArchUdpClient(port).RevertSessionShaderAsync(previousPresetPath, _launch.ContentPath, () => OwnsEndpoint(port), ct);

    /// <summary>
    /// Parses <c>/proc/net/udp</c> lines and returns socket inodes listening on IPv4 loopback (<c>0100007F</c>)
    /// or wildcard (<c>00000000</c>) at <paramref name="port"/>. Pure and cross-platform testable.
    /// </summary>
    public static IReadOnlySet<string> ParseProcNetUdpInodes(IEnumerable<string> procNetUdpLines, int port)
    {
        var inodes = new HashSet<string>(StringComparer.Ordinal);
        if (port is < 1024 or > 65535) return inodes;
        var expectedPortHex = port.ToString("X4", CultureInfo.InvariantCulture);

        foreach (var rawLine in procNetUdpLines)
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("sl", StringComparison.OrdinalIgnoreCase)) continue;
            var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // Columns: sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid timeout inode ...
            if (parts.Length < 10) continue;
            var local = parts[1];
            var colon = local.IndexOf(':');
            if (colon <= 0 || colon + 1 >= local.Length) continue;
            var ipHex = local[..colon];
            var portHex = local[(colon + 1)..];
            if (!portHex.Equals(expectedPortHex, StringComparison.OrdinalIgnoreCase)) continue;
            if (!ipHex.Equals("0100007F", StringComparison.OrdinalIgnoreCase)
                && !ipHex.Equals("00000000", StringComparison.OrdinalIgnoreCase)) continue;
            var inode = parts[9];
            if (inode.Length > 0 && inode != "0" && inode.All(char.IsAsciiDigit))
                inodes.Add(inode);
        }
        return inodes;
    }

    [SupportedOSPlatform("linux")]
    internal bool OwnsEndpoint(int port)
    {
        if (port == 0 || !_isActive() || !File.Exists("/proc/net/udp")) return false;
        try
        {
            var inodes = ParseProcNetUdpInodes(File.ReadLines("/proc/net/udp"), port);
            if (inodes.Count == 0) return false;

            var pids = _launch.IsIsolated
                ? LinuxProcfs.ReadSession(_launch.RootProcessId).Select(p => p.Id).Prepend(_launch.RootProcessId).Distinct()
                : [_launch.RootProcessId];

            foreach (var pid in pids)
            {
                var fdDir = $"/proc/{pid.ToString(CultureInfo.InvariantCulture)}/fd";
                if (!Directory.Exists(fdDir)) continue;
                try
                {
                    foreach (var fd in Directory.EnumerateFileSystemEntries(fdDir))
                    {
                        try
                        {
                            var target = File.ResolveLinkTarget(fd, returnFinalTarget: false)?.Name
                                ?? new FileInfo(fd).LinkTarget;
                            if (target is null || !target.StartsWith("socket:[", StringComparison.Ordinal) || !target.EndsWith(']'))
                                continue;
                            var inode = target[8..^1];
                            if (inodes.Contains(inode))
                                return _isActive();
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private string ResolveConfigBaseExecutable()
    {
        if (ResolveConfigPath() is { } cfg && Path.GetDirectoryName(cfg) is { } cfgDir)
            return Path.Combine(cfgDir, "retroarch");
        return _launch.ExecutablePath;
    }

    private string? ResolveCoreFolderName()
    {
        var args = _launch.Arguments;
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
}
