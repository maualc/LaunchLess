using System.Diagnostics;
using System.Runtime.Versioning;
using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxPlatform : ILaunchLessPlatform, IShellIntegration, IDiscordIpcTransport, IAppUpdaterBackend
{
    private readonly XdgPlatformPaths _paths;
    private readonly LinuxSecretProtector _secrets;
    private readonly LinuxGameLauncher _launcher;
    private readonly LinuxQuickControls _quickControls;
    private readonly LinuxDisplayProfileBackend _displayProfiles;
    private readonly LinuxPerformanceTelemetry _telemetry;
    private readonly LinuxGameOverlayHost _overlayHost;

    public LinuxPlatform(XdgPlatformPaths paths)
    {
        _paths = paths;
        _secrets = new LinuxSecretProtector(paths);
        _launcher = new LinuxGameLauncher();
        _quickControls = new LinuxQuickControls(_launcher);
        _displayProfiles = new LinuxDisplayProfileBackend(_launcher);
        _telemetry = new LinuxPerformanceTelemetry();
        _overlayHost = new LinuxGameOverlayHost();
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
    public IImageCodecService ImageCodec => SkiaImageCodecService.Shared;
    public IProcessTreeTracker? ProcessTracker => null;
    public IGameSuspensionService? GameSuspension => null;
    public IGameLauncherBackend? GameLauncher => null;
    public ICompatibilityRuntimeManager? CompatibilityRuntimes => null;
    public IStoreInstallationScanner? StoreScanner => null;
    public IAudioPlaybackBackend? AudioPlayback => null;
    public ISystemAudioMixer SystemAudioMixer => _quickControls;
    public IVideoPlaybackBackend? VideoPlayback => null;
    public IAuthBrowserHost? AuthBrowser => null;
    public ISystemDeviceControls DeviceControls => _quickControls;
    public IPowerActions PowerActions => _quickControls;
    public IDisplayProfileBackend DisplayProfiles => _displayProfiles;
    public IPerformanceTelemetryBackend PerformanceTelemetry => _telemetry;
    public IGameOverlayHost GameOverlay => _overlayHost;
    public IDiscordIpcTransport DiscordIpc => this;
    public IShellIntegration Shell => this;
    public IAppUpdaterBackend Updater => this;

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
