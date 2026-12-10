using LaunchLess.Desktop.Models;

namespace LaunchLess.Core.Platform;

public sealed record PlatformCapabilities(
    string OperatingSystemName,
    bool SupportsLocalXboxInstalls,
    bool SupportsCompatibilityRuntimes,
    bool SupportsGameSuspension,
    bool SupportsSystemTray,
    bool SupportsInGameOverlay,
    bool SupportsGamescopeSession);

public sealed record ImageInspectionResult(
    string Format,
    int Width,
    int Height,
    int FrameCount,
    bool IsAnimated);

public sealed record ProcessIdentity(int ProcessId, long StartToken, string? ExecutablePath = null);

public sealed record SystemAudioOutputDevice(string Id, string DisplayName, bool IsDefault);

public sealed record ApplicationAudioStream(string StreamId, int ProcessId, string ApplicationName, int VolumePercent, bool IsMuted);

public sealed record SystemBatteryInfo(bool IsPresent, double? Percentage, bool IsCharging, TimeSpan? TimeRemaining, bool IsPortableDevice);

public sealed record WifiNetworkInfo(string Ssid, int SignalStrength, bool IsSecured, bool IsConnected, string? ObjectPath = null);

public sealed record BluetoothDeviceInfo(string Address, string Name, bool IsPaired, bool IsConnected, string? Icon, string? ObjectPath = null);

public sealed record DisplayOutputInfo(string Id, string Name, int Width, int Height, double RefreshRateHz, bool IsPrimary, bool HdrSupported, bool HdrEnabled);

public sealed record PerformanceTelemetrySnapshot(double CpuPercent, double? GpuPercent, double MemoryUsedGiB, double MemoryTotalGiB, double? CpuTempC = null, double? GpuTempC = null);

public sealed record OverlayEnvironmentInfo(string SessionKind, bool SupportsNativeOverlay, bool SupportsGlobalShortcuts, string Summary);

public sealed record CompatibilityRuntimeEntry(string Id, string DisplayName, string DirectoryPath, string Source, bool IsManaged);

public interface IUiDispatcher
{
    bool CheckAccess();
    void Post(Action action);
    Task InvokeAsync(Action action, CancellationToken ct = default);
    IPlatformTimer CreateTimer(TimeSpan interval, Action tick);
}

public interface IPlatformTimer : IDisposable
{
    TimeSpan Interval { get; set; }
    bool IsRunning { get; }
    void Start();
    void Stop();
}

public interface IImageCodecService
{
    ImageInspectionResult? Inspect(Stream stream, int maxDimension = 16384, long maxPixels = 64_000_000);
    ImageInspectionResult? InspectFile(string path, int maxDimension = 16384, long maxPixels = 64_000_000);
    byte[] ResizeToPng(Stream source, int maxWidth, int maxHeight, int maxInputDimension = 16384, long maxInputPixels = 64_000_000);
    bool TryCreateThumbnail(string sourcePath, string destinationPngPath, int maxWidth, int maxHeight);
}

public interface IProcessTreeTracker
{
    IReadOnlyList<ProcessIdentity> EnumerateTrackedProcesses(int rootPid);
    bool IsProcessAlive(ProcessIdentity identity);
    Task<bool> TerminateGracefullyAsync(int rootPid, TimeSpan gracePeriod, CancellationToken ct = default);
}

public interface IGameSuspensionService
{
    bool IsSupported { get; }
    Task<bool> SuspendAsync(int rootPid, CancellationToken ct = default);
    Task<bool> ResumeAsync(int rootPid, CancellationToken ct = default);
    Task<int> RecoverOrphanedSuspendedProcessesAsync(CancellationToken ct = default);
}

public interface IGameLauncherBackend
{
    Task<bool> LaunchCopyAsync(GameCopy copy, CancellationToken ct = default);
}

public interface ICompatibilityRuntimeManager
{
    bool IsSupported { get; }
    IReadOnlyList<CompatibilityRuntimeEntry> DiscoverRuntimes();
    string? GetDefaultRuntimeId();
    Task SetDefaultRuntimeIdAsync(string? runtimeId, CancellationToken ct = default);
    Task<bool> DeleteManagedRuntimeAsync(string runtimeId, CancellationToken ct = default);
}

public interface IStoreInstallationScanner
{
    Task<IReadOnlyList<string>> DiscoverStoreRootsAsync(string storeKey, CancellationToken ct = default);
}

public interface IAudioPlaybackBackend : IDisposable
{
    bool IsPlaying { get; }
    double Volume { get; set; }
    bool IsMuted { get; set; }
    void PlayFile(string filePath, bool loop = false);
    void PlayPcm16(ReadOnlySpan<short> samples, int sampleRate, int channels = 1);
    void Stop();
}

public interface ISystemAudioMixer
{
    Task<(int? VolumePercent, bool? IsMuted)> GetMasterVolumeAsync(CancellationToken ct = default);
    Task<bool> SetMasterVolumeAsync(int volumePercent, CancellationToken ct = default);
    Task<bool> SetMasterMuteAsync(bool muted, CancellationToken ct = default);
    Task<IReadOnlyList<SystemAudioOutputDevice>> ListOutputsAsync(CancellationToken ct = default);
    Task<bool> SetDefaultOutputAsync(string deviceId, CancellationToken ct = default);
    Task<IReadOnlyList<ApplicationAudioStream>> ListProcessStreamsAsync(IReadOnlyCollection<int> processIds, CancellationToken ct = default);
    Task<bool> SetStreamVolumeAsync(string streamId, int volumePercent, CancellationToken ct = default);
    Task<bool> SetStreamMuteAsync(string streamId, bool muted, CancellationToken ct = default);
}

public interface IVideoPlaybackBackend : IDisposable
{
    bool IsAvailable { get; }
    bool IsPlaying { get; }
    bool IsMuted { get; set; }
    void Load(string mediaUriOrPath, bool loop = false);
    void Pause();
    void Resume();
    void Stop();
}

public interface IAuthBrowserHost
{
    bool SupportsEmbeddedBrowser { get; }
    bool SupportsLoopbackOAuth { get; }
    Task<Uri?> AuthenticateAsync(Uri authorizeUri, Uri expectedCallbackPrefix, CancellationToken ct = default);
}

public interface IConnectivityMonitor
{
    Task<bool> IsOnlineAsync(CancellationToken ct = default);
    Task<string> GetConnectivityStateAsync(CancellationToken ct = default);
}

public interface ISystemDeviceControls : IConnectivityMonitor
{
    Task<SystemBatteryInfo> GetBatteryAsync(CancellationToken ct = default);
    Task<int?> GetBrightnessPercentAsync(CancellationToken ct = default);
    Task<bool> SetBrightnessPercentAsync(int percent, CancellationToken ct = default);
    Task<(string? ActiveProfile, IReadOnlyList<string> AvailableProfiles)> GetPowerProfilesAsync(CancellationToken ct = default);
    Task<bool> SetPowerProfileAsync(string profile, CancellationToken ct = default);
    Task<bool?> GetWifiEnabledAsync(CancellationToken ct = default);
    Task<bool> SetWifiEnabledAsync(bool enabled, CancellationToken ct = default);
    Task<IReadOnlyList<WifiNetworkInfo>> ListWifiNetworksAsync(CancellationToken ct = default);
    Task<bool> ConnectWifiAsync(string ssid, string? password = null, CancellationToken ct = default);
    Task<IReadOnlyList<BluetoothDeviceInfo>> ListBluetoothDevicesAsync(CancellationToken ct = default);
    Task<bool> SetBluetoothDeviceConnectedAsync(string objectPath, bool connect, CancellationToken ct = default);
}

public interface IPowerActions
{
    Task<(bool CanSuspend, bool CanReboot, bool CanPowerOff)> GetCapabilitiesAsync(CancellationToken ct = default);
    Task<bool> SuspendAsync(CancellationToken ct = default);
    Task<bool> RebootAsync(CancellationToken ct = default);
    Task<bool> PowerOffAsync(CancellationToken ct = default);
}

public interface IDisplayProfileBackend
{
    Task<IReadOnlyList<DisplayOutputInfo>> GetDisplaysAsync(CancellationToken ct = default);
    Task<bool> ApplyModeAsync(string displayId, int width, int height, double refreshRateHz, bool? hdrEnabled = null, CancellationToken ct = default);
}

public interface IPerformanceTelemetryBackend
{
    Task<PerformanceTelemetrySnapshot> ReadSnapshotAsync(CancellationToken ct = default);
}

public interface IGameOverlayHost
{
    OverlayEnvironmentInfo DetectEnvironment();
    Task<bool> RegisterGlobalShortcutAsync(string shortcutId, string description, string preferredTrigger, Action onActivated, CancellationToken ct = default);
    Task UnregisterGlobalShortcutsAsync(CancellationToken ct = default);
}

public interface IDiscordIpcTransport
{
    IReadOnlyList<string> DiscoverEndpoints();
}

public interface IShellIntegration
{
    Task<bool> OpenPathOrUriAsync(string target, CancellationToken ct = default);
    bool MoveToTrash(string path);
    Task<bool> IsAutostartEnabledAsync(CancellationToken ct = default);
    Task<bool> SetAutostartEnabledAsync(bool enabled, CancellationToken ct = default);
    Task<bool> TryNotifyAsync(string title, string body, CancellationToken ct = default);
    Task<IAsyncDisposable?> AcquireSleepInhibitorAsync(string reason, CancellationToken ct = default);
    void TrimWorkingSet();
}

public interface IAppUpdaterBackend
{
    string DetectChannel();
    bool SupportsInPlaceUpdate { get; }
}
