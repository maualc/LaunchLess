using System.Runtime.Versioning;
using LaunchLess.Desktop.Infrastructure;
using LaunchLess.Desktop.Services;

namespace LaunchLess.Platform.Linux;

[SupportedOSPlatform("linux")]
public sealed class LinuxLibrarySession : IDisposable
{
    private const UnixFileMode PrivateDirectory =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static int _active;
    private readonly SemaphoreSlim _profileGate = new(1, 1);
    private FileStream? _instanceLock;
    private readonly LinuxInstanceActivation? _activation;

    private LinuxLibrarySession(FileStream instanceLock, LibraryStore store, LinuxSteamInstallation steam, LinuxInstanceActivation? activation)
    {
        _instanceLock = instanceLock;
        Store = store;
        Steam = steam;
        _activation = activation;
    }

    public LibraryStore Store { get; private set; }
    public LinuxSteamInstallation Steam { get; }
    public string DataRoot => AppDataPaths.ApplicationRoot;
    public string ProfileDataRoot => AppDataPaths.ProfileDataRoot;
    public string PluginsRoot => AppDataPaths.PluginsRoot;

    public async Task SwitchProfileAsync(string profileId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
        await _profileGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _instanceLock) is null) throw new ObjectDisposedException(nameof(LinuxLibrarySession));
            var profiles = Store.Profiles ?? throw new InvalidOperationException("The local profile directory is unavailable.");
            if (await profiles.GetActiveProfileIdAsync(ct).ConfigureAwait(false) == profileId) return;
            if (await profiles.GetProfileAsync(profileId, ct).ConfigureAwait(false) is null)
                throw new InvalidOperationException("The selected local profile is unavailable.");
            if (await Store.HasRunningPlaySessionAsync(ct).ConfigureAwait(false))
                throw new InvalidOperationException("Finish the current game session before changing profiles.");

            var next = new LibraryStore(profiles.DatabasePathFor(profileId), profiles);
            await next.InitializeAsync(ct).ConfigureAwait(false);
            await profiles.SetActiveProfileAsync(profileId, ct).ConfigureAwait(false);
            AppDataPaths.ProfileDataRoot = profiles.DataRootFor(profileId);
            Store = next;
        }
        finally { _profileGate.Release(); }
    }

    public static async Task<LinuxLibrarySession> OpenAsync(XdgPlatformPaths paths, CancellationToken cancellationToken = default) =>
        (await OpenOrActivateAsync(paths, null, null, cancellationToken))!;

    public static async Task<LinuxLibrarySession?> OpenOrActivateAsync(XdgPlatformPaths paths, LinuxActivationRequest? request,
        Action<LinuxActivationRequest>? onActivation, CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new InvalidOperationException("The LaunchLess library is already open in this process.");

        FileStream? instanceLock = null;
        LinuxInstanceActivation? activation = null;
        try
        {
            AppDataPaths.SelectPlatformRoot(paths);
            var runtimeDirectory = PrepareRuntimeDirectory(paths);
            var socketPath = Path.Combine(runtimeDirectory, $"ipc{AppDataPaths.InstanceSuffix}.sock");
            try
            {
                instanceLock = AppDataPaths.IsPortable ? AppDataPaths.LockPortableRoot() : LockInstalledInstance(runtimeDirectory);
            }
            catch (IOException) when (request is not null)
            {
                if (!await LinuxInstanceActivation.SendAsync(socketPath, request, cancellationToken)) throw;
                Volatile.Write(ref _active, 0);
                return null;
            }
            if (onActivation is not null) activation = LinuxInstanceActivation.Listen(socketPath, onActivation);

            var steam = new LinuxSteamInstallation(paths);
            string? FindSteamRoot() => steam.FindClients().FirstOrDefault()?.Root;
            SteamInstallationScanner.SetRootLocator(FindSteamRoot);
            GameArtworkResolver.SetSteamDirectoryLocator(FindSteamRoot);

            var profiles = new ProfileDirectory(AppDataPaths.ApplicationRoot);
            await profiles.InitializeAsync(cancellationToken);
            var profileId = await profiles.GetActiveProfileIdAsync(cancellationToken);
            AppDataPaths.ProfileDataRoot = profiles.DataRootFor(profileId);
            var store = new LibraryStore(profiles.DatabasePathFor(profileId), profiles);
            await store.InitializeAsync(cancellationToken);
            return new(instanceLock, store, steam, activation);
        }
        catch
        {
            try { activation?.Dispose(); }
            finally
            {
                instanceLock?.Dispose();
                Volatile.Write(ref _active, 0);
            }
            throw;
        }
    }

    private static string PrepareRuntimeDirectory(XdgPlatformPaths paths)
    {
        var directory = Directory.CreateDirectory(paths.RuntimeDirectory, PrivateDirectory);
        if (directory.LinkTarget is not null || File.GetUnixFileMode(directory.FullName) != PrivateDirectory)
            throw new IOException("LaunchLess requires a private runtime directory with permissions 0700.");
        return directory.FullName;
    }

    private static FileStream LockInstalledInstance(string runtimeDirectory)
    {
        var path = Path.Combine(runtimeDirectory, "instance.lock");
        if (new FileInfo(path).LinkTarget is not null)
            throw new IOException("The LaunchLess instance lock cannot be a symbolic link.");

        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        });
    }

    public void Dispose()
    {
        var instanceLock = Interlocked.Exchange(ref _instanceLock, null);
        if (instanceLock is null) return;
        try { _activation?.Dispose(); }
        finally
        {
            instanceLock.Dispose();
            Volatile.Write(ref _active, 0);
        }
    }
}
