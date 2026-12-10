using System.Diagnostics;
using LaunchLess.Core.Platform;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Platform.Windows;

public sealed class WindowsPlatform : ILaunchLessPlatform, IShellIntegration, IDiscordIpcTransport, IAppUpdaterBackend
{
    public static WindowsPlatform Current { get; } = new();

    public PlatformCapabilities Capabilities { get; } = new(
        OperatingSystemName: "Windows",
        SupportsLocalXboxInstalls: true,
        SupportsCompatibilityRuntimes: false,
        SupportsGameSuspension: true,
        SupportsSystemTray: true,
        SupportsInGameOverlay: true,
        SupportsGamescopeSession: false);

    public IPlatformPaths Paths => WindowsPlatformPaths.Current;
    public ISecretProtector Secrets => DpapiSecretProtector.Shared;
    public IImageCodecService ImageCodec => SkiaImageCodecService.Shared;
    public IProcessTreeTracker? ProcessTracker => null;
    public IGameSuspensionService? GameSuspension => null;
    public IGameLauncherBackend? GameLauncher => null;
    public ICompatibilityRuntimeManager? CompatibilityRuntimes => null;
    public IStoreInstallationScanner? StoreScanner => null;
    public IAudioPlaybackBackend? AudioPlayback => null;
    public ISystemAudioMixer? SystemAudioMixer => null;
    public IVideoPlaybackBackend? VideoPlayback => null;
    public IAuthBrowserHost? AuthBrowser => null;
    public ISystemDeviceControls? DeviceControls => null;
    public IPowerActions? PowerActions => null;
    public IDisplayProfileBackend? DisplayProfiles => null;
    public IPerformanceTelemetryBackend? PerformanceTelemetry => null;
    public IGameOverlayHost? GameOverlay => null;
    public IDiscordIpcTransport DiscordIpc => this;
    public IShellIntegration Shell => this;
    public IAppUpdaterBackend Updater => this;

    public Task<bool> OpenPathOrUriAsync(string target, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(target)) return Task.FromResult(false);
        try
        {
            using var p = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return Task.FromResult(p is not null);
        }
        catch { return Task.FromResult(false); }
    }

    public bool MoveToTrash(string path) => false;
    public Task<bool> IsAutostartEnabledAsync(CancellationToken ct = default) => Task.FromResult(false);
    public Task<bool> SetAutostartEnabledAsync(bool enabled, CancellationToken ct = default) => Task.FromResult(false);
    public Task<bool> TryNotifyAsync(string title, string body, CancellationToken ct = default) => Task.FromResult(false);
    public Task<IAsyncDisposable?> AcquireSleepInhibitorAsync(string reason, CancellationToken ct = default) => Task.FromResult<IAsyncDisposable?>(null);
    public void TrimWorkingSet() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false, compacting: true);

    public IReadOnlyList<string> DiscoverEndpoints() =>
        Enumerable.Range(0, 10).Select(i => $@"\\.\pipe\discord-ipc-{i}").ToArray();

    public string DetectChannel() => AppDataPaths.IsPortable ? "Portable" : "Installer";
    public bool SupportsInPlaceUpdate => !AppDataPaths.IsPortable;
}

public sealed class WindowsPlatformPaths : IPlatformPaths
{
    public static WindowsPlatformPaths Current { get; } = new();

    public string PackageDirectory => AppContext.BaseDirectory;
    public string DataDirectory => AppDataPaths.ApplicationRoot;
    public string ConfigDirectory => AppDataPaths.ApplicationRoot;
    public string CacheDirectory => Path.Combine(AppDataPaths.ApplicationRoot, "Cache");
    public string StateDirectory => AppDataPaths.ApplicationRoot;
    public string RuntimeDirectory => AppDataPaths.ApplicationRoot;
}

public sealed class DpapiSecretProtector : ISecretProtector
{
    public static DpapiSecretProtector Shared { get; } = new();

    public Task<byte[]> ProtectAsync(ReadOnlyMemory<byte> plaintext, string scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(DataProtectionHelper.Protect(plaintext.ToArray(), scope));
    }

    public Task<byte[]> UnprotectAsync(ReadOnlyMemory<byte> ciphertext, string scope, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(DataProtectionHelper.Unprotect(ciphertext.ToArray(), scope));
    }
}
