namespace LaunchLess.Core.Platform;

public interface ILaunchLessPlatform
{
    PlatformCapabilities Capabilities { get; }
    IPlatformPaths Paths { get; }
    ISecretProtector Secrets { get; }
    IImageCodecService ImageCodec { get; }
    IProcessTreeTracker? ProcessTracker { get; }
    IGameSuspensionService? GameSuspension { get; }
    IGameLauncherBackend? GameLauncher { get; }
    ICompatibilityRuntimeManager? CompatibilityRuntimes { get; }
    IStoreInstallationScanner? StoreScanner { get; }
    IAudioPlaybackBackend? AudioPlayback { get; }
    ISystemAudioMixer? SystemAudioMixer { get; }
    IVideoPlaybackBackend? VideoPlayback { get; }
    IAuthBrowserHost? AuthBrowser { get; }
    ISystemDeviceControls? DeviceControls { get; }
    IPowerActions? PowerActions { get; }
    IDisplayProfileBackend? DisplayProfiles { get; }
    IPerformanceTelemetryBackend? PerformanceTelemetry { get; }
    IGameOverlayHost? GameOverlay { get; }
    IDiscordIpcTransport? DiscordIpc { get; }
    IShellIntegration? Shell { get; }
    IAppUpdaterBackend? Updater { get; }
}
