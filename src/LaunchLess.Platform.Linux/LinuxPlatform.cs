using System.Diagnostics;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Models;
using LaunchLess.Platform.Linux.Cef;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxPlatform : ILaunchLessPlatform, IShellIntegration, IDiscordIpcTransport, IAppUpdaterBackend,
    IProcessTreeTracker, IGameSuspensionService, IGameLauncherBackend, ICompatibilityRuntimeManager, IStoreInstallationScanner
{
    private readonly XdgPlatformPaths _paths;
    private readonly LinuxSecretProtector _secrets;
    private readonly LinuxGameLauncher _launcher;
    private readonly LinuxQuickControls _quickControls;
    private readonly LinuxDisplayProfileBackend _displayProfiles;
    private readonly LinuxPerformanceTelemetry _telemetry;
    private readonly LinuxGameOverlayHost _overlayHost;
    private readonly LinuxSdlAudioBackend _audioBackend;
    private readonly LinuxLoopbackOAuthListener _authBrowser;
    private readonly CefOffscreenRuntime _cefRuntime;
    private readonly LinuxGameSessionRegistry _sessionRegistry = new();
    private string? _defaultProtonId;

    public LinuxPlatform(XdgPlatformPaths paths)
    {
        _paths = paths;
        _secrets = new LinuxSecretProtector(paths);
        _launcher = LinuxGameLauncher.CreateFor(paths);
        _quickControls = new LinuxQuickControls(_launcher);
        _displayProfiles = new LinuxDisplayProfileBackend(_launcher);
        _telemetry = new LinuxPerformanceTelemetry();
        _overlayHost = new LinuxGameOverlayHost();
        _audioBackend = new LinuxSdlAudioBackend();
        _authBrowser = new LinuxLoopbackOAuthListener();
        _cefRuntime = new CefOffscreenRuntime(paths);
    }

    public PlatformCapabilities Capabilities => new(
        OperatingSystemName: "Linux",
        SupportsLocalXboxInstalls: false,
        SupportsCompatibilityRuntimes: true,
        SupportsGameSuspension: true,
        SupportsSystemTray: true,
        SupportsInGameOverlay: true,
        SupportsGamescopeSession: _overlayHost.DetectEnvironment().SessionKind == "Gamescope");

    public IPlatformPaths Paths => _paths;
    public ISecretProtector Secrets => _secrets;
    public LinuxSecretProtector LinuxSecrets => _secrets;
    public LinuxQuickControls QuickControls => _quickControls;
    public LinuxGameSessionRegistry SessionRegistry => _sessionRegistry;
    public CefOffscreenRuntime CefRuntime => _cefRuntime;
    public IImageCodecService ImageCodec => SkiaImageCodecService.Shared;
    public IProcessTreeTracker ProcessTracker => this;
    public IGameSuspensionService GameSuspension => this;
    public IGameLauncherBackend GameLauncher => this;
    public ICompatibilityRuntimeManager CompatibilityRuntimes => this;
    public IStoreInstallationScanner StoreScanner => this;
    public IAudioPlaybackBackend AudioPlayback => _audioBackend;
    public ISystemAudioMixer SystemAudioMixer => _quickControls;
    public IVideoPlaybackBackend? VideoPlayback => null;
    public IAuthBrowserHost AuthBrowser => _authBrowser;
    public ISystemDeviceControls DeviceControls => _quickControls;
    public IPowerActions PowerActions => _quickControls;
    public IDisplayProfileBackend DisplayProfiles => _displayProfiles;
    public IPerformanceTelemetryBackend PerformanceTelemetry => _telemetry;
    public IGameOverlayHost GameOverlay => _overlayHost;
    public IDiscordIpcTransport DiscordIpc => this;
    public IShellIntegration Shell => this;
    public IAppUpdaterBackend Updater => this;

    // IProcessTreeTracker
    public IReadOnlyList<ProcessIdentity> EnumerateTrackedProcesses(int rootPid) =>
        LinuxProcfs.ReadProcessTree(rootPid)
            .Select(p => new ProcessIdentity(p.Id, (long)p.StartTime, p.CommandName))
            .ToArray();

    public bool IsProcessAlive(ProcessIdentity identity) =>
        LinuxProcfs.ReadProcess(identity.ProcessId) is { } proc && (long)proc.StartTime == identity.StartToken;

    public async Task<bool> TerminateGracefullyAsync(int rootPid, TimeSpan gracePeriod, CancellationToken ct = default)
    {
        var tree = LinuxProcfs.ReadProcessTree(rootPid);
        LinuxSuspensionGuard.SendTerminateOrKill(tree, forceKill: false);
        var deadline = DateTimeOffset.UtcNow + gracePeriod;
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (LinuxProcfs.ReadProcess(rootPid) is null) return true;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
        LinuxSuspensionGuard.SendTerminateOrKill(LinuxProcfs.ReadProcessTree(rootPid), forceKill: true);
        return LinuxProcfs.ReadProcess(rootPid) is null;
    }

    // IGameSuspensionService
    bool IGameSuspensionService.IsSupported => true;

    public Task<bool> SuspendAsync(int rootPid, CancellationToken ct = default)
    {
        var treeInfo = LinuxProcfs.EnumerateProcessTreeInfo(rootPid);
        if (LinuxSuspensionGuard.HasQuickResumeBlockingProcess(treeInfo))
            return Task.FromResult(false);
        var ownCgroup = LinuxProcfs.TryFindCgroupDirectory(Environment.ProcessId);
        var cgroup = LinuxProcfs.TryFindCgroupDirectory(rootPid);
        if (cgroup is not null && !string.Equals(cgroup, ownCgroup, StringComparison.Ordinal)
            && LinuxSuspensionGuard.TrySetCgroupFrozen(cgroup, true))
            return Task.FromResult(true);
        var count = 0;
        foreach (var proc in LinuxProcfs.ReadProcessTree(rootPid))
        {
            if (!LinuxSuspensionGuard.IsExcludedFromPause(proc.CommandName)
                && LinuxSuspensionGuard.TrySignalProcess(proc.Id, proc.StartTime, 19))
                count++;
        }
        return Task.FromResult(count > 0);
    }

    public Task<bool> ResumeAsync(int rootPid, CancellationToken ct = default)
    {
        var ownCgroup = LinuxProcfs.TryFindCgroupDirectory(Environment.ProcessId);
        var cgroup = LinuxProcfs.TryFindCgroupDirectory(rootPid);
        if (cgroup is not null && !string.Equals(cgroup, ownCgroup, StringComparison.Ordinal)
            && LinuxSuspensionGuard.TrySetCgroupFrozen(cgroup, false))
            return Task.FromResult(true);
        var count = 0;
        foreach (var proc in LinuxProcfs.ReadProcessTree(rootPid))
        {
            if (LinuxSuspensionGuard.TrySignalProcess(proc.Id, proc.StartTime, 18))
                count++;
        }
        return Task.FromResult(count > 0);
    }

    public Task<int> RecoverOrphanedSuspendedProcessesAsync(CancellationToken ct = default) =>
        Task.FromResult(LinuxSuspensionGuard.RecoverOrphanedPausedProcesses(_paths.RuntimeDirectory));

    // IGameLauncherBackend
    public Task<bool> LaunchCopyAsync(GameCopy copy, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(copy.LaunchTarget)) return Task.FromResult(false);
            var start = _launcher.PrepareNativeLaunch(copy.LaunchTarget, LaunchLess.Desktop.Services.LaunchArguments.Tokenize(copy.Arguments), copy.WorkingDirectory);
            using var proc = Process.Start(start);
            return Task.FromResult(proc is not null);
        }
        catch { return Task.FromResult(false); }
    }

    // ICompatibilityRuntimeManager
    bool ICompatibilityRuntimeManager.IsSupported => true;

    public IReadOnlyList<CompatibilityRuntimeEntry> DiscoverRuntimes()
    {
        var managedRoot = Path.Combine(_paths.DataDirectory, "Runtimes", "Proton");
        var compat = new LinuxGameCompatibility(_paths.DataDirectory, new LinuxSteamInstallation(_paths), _launcher);
        return compat.FindProtonInstallations()
            .Select(r =>
            {
                var managed = r.Directory.StartsWith(managedRoot, StringComparison.Ordinal);
                return new CompatibilityRuntimeEntry(r.Id, r.Id, r.Directory, managed ? "LaunchLess" : "Steam", managed);
            })
            .ToArray();
    }

    public string? GetDefaultRuntimeId() => _defaultProtonId;

    public Task SetDefaultRuntimeIdAsync(string? runtimeId, CancellationToken ct = default)
    {
        _defaultProtonId = string.IsNullOrWhiteSpace(runtimeId) ? null : runtimeId.Trim();
        return Task.CompletedTask;
    }

    public Task<bool> DeleteManagedRuntimeAsync(string runtimeId, CancellationToken ct = default)
    {
        var installer = new ProtonReleaseInstaller(_paths.DataDirectory);
        return Task.FromResult(installer.DeleteManagedInstallation(runtimeId));
    }

    // IStoreInstallationScanner
    public Task<IReadOnlyList<string>> DiscoverStoreRootsAsync(string storeKey, CancellationToken ct = default)
    {
        if (string.Equals(storeKey, "Steam", StringComparison.OrdinalIgnoreCase))
        {
            IReadOnlyList<string> roots = new LinuxSteamInstallation(_paths).FindClients().Select(s => s.Root).ToArray();
            return Task.FromResult(roots);
        }
        return Task.FromResult<IReadOnlyList<string>>(LinuxWineStoreScanner.DiscoverAllKnownPrefixes(_paths));
    }

    // IShellIntegration
    public async Task<bool> OpenPathOrUriAsync(string target, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(target)) return false;
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            if (await XdgPortalClient.TryOpenUriAsync(uri.AbsoluteUri, ct).ConfigureAwait(false))
                return true;
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo("xdg-open") { UseShellExecute = false, ArgumentList = { target } });
            return process is not null;
        }
        catch { return false; }
    }

    public bool MoveToTrash(string path)
    {
        try { _ = LinuxShellIntegration.MoveToTrash(path, _paths); return true; }
        catch { return false; }
    }

    public Task<bool> IsAutostartEnabledAsync(CancellationToken ct = default) =>
        Task.FromResult(LinuxShellIntegration.IsAutostartEnabled(_paths));

    public Task<bool> SetAutostartEnabledAsync(bool enabled, CancellationToken ct = default) =>
        LinuxShellIntegration.SetAutostartAsync(_paths, enabled, startInConsole: false, ct);

    public Task<bool> TryNotifyAsync(string title, string body, CancellationToken ct = default) =>
        LinuxShellIntegration.TryNotifyAsync(title, body, ct);

    public Task<IAsyncDisposable?> AcquireSleepInhibitorAsync(string reason, CancellationToken ct = default) =>
        LinuxShellIntegration.TryAcquireBestSleepInhibitorAsync(reason, ct);

    public void TrimWorkingSet() => LinuxMemoryTrimmer.TrimWorkingSet();

    public IReadOnlyList<string> DiscoverEndpoints() => LinuxDiscordPresence.EnumerateSocketPaths();

    public string DetectChannel() => LinuxAppImageUpdater.GetChannel(_paths.PackageDirectory).ToString();

    public bool SupportsInPlaceUpdate =>
        LinuxAppImageUpdater.GetChannel(_paths.PackageDirectory) == LaunchLess.Desktop.Services.AppUpdateChannel.AppImage;
}
