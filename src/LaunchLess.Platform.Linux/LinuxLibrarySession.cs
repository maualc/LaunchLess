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
    private FileStream? _instanceLock;

    private LinuxLibrarySession(FileStream instanceLock, LibraryStore store, LinuxSteamInstallation steam)
    {
        _instanceLock = instanceLock;
        Store = store;
        Steam = steam;
    }

    public LibraryStore Store { get; }
    public LinuxSteamInstallation Steam { get; }
    public string DataRoot => AppDataPaths.ApplicationRoot;

    public static async Task<LinuxLibrarySession> OpenAsync(XdgPlatformPaths paths, CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref _active, 1, 0) != 0)
            throw new InvalidOperationException("The LaunchLess library is already open in this process.");

        FileStream? instanceLock = null;
        try
        {
            AppDataPaths.SelectPlatformRoot(paths);
            instanceLock = AppDataPaths.IsPortable ? AppDataPaths.LockPortableRoot() : LockInstalledInstance(paths);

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
            return new(instanceLock, store, steam);
        }
        catch
        {
            instanceLock?.Dispose();
            Volatile.Write(ref _active, 0);
            throw;
        }
    }

    private static FileStream LockInstalledInstance(XdgPlatformPaths paths)
    {
        var directory = Directory.CreateDirectory(paths.RuntimeDirectory, PrivateDirectory);
        if (directory.LinkTarget is not null || File.GetUnixFileMode(directory.FullName) != PrivateDirectory)
            throw new IOException("LaunchLess requires a private runtime directory with permissions 0700.");
        var path = Path.Combine(directory.FullName, "instance.lock");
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
        try { instanceLock.Dispose(); }
        finally { Volatile.Write(ref _active, 0); }
    }
}
