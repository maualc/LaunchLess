using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using LaunchLess.Core.Platform;

namespace LaunchLess.Desktop.Infrastructure;

/// <summary>
/// Where LaunchLess keeps its files. Everything a profile owns (its library, store sign-ins, caches and web sessions) lives in
/// the data folder of that profile; only the profile list, the machine settings and the logs live in the application folder.
/// </summary>
internal static class AppDataPaths
{
    private static readonly string InstalledRoot =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LaunchLess");
    internal const string PortableMarker = "portable.marker";
    internal static bool IsPortable { get; private set; }
    internal static string? PortablePackageRoot { get; private set; }
    private static string? _portableRuntimeRoot;
    private static string _installedRoot = InstalledRoot;
    private static string? _stateRoot;
    public static string ApplicationRoot { get; private set; } = InstalledRoot;

    public static string LegacyApplicationRoot { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LauncherLess");

    private static string? _profileDataRoot;

    /// <summary>The data folder of the profile whose session is open. It changes when another profile's session opens.</summary>
    public static string ProfileDataRoot
    {
        get => _profileDataRoot ?? ApplicationRoot;
        set => _profileDataRoot = Path.GetFullPath(value);
    }

    /// <summary>The browser sessions (cookies and sign-ins) of the stores, which belong to the open profile.</summary>
    public static string WebProfilesRoot => WebProfilesFor(ProfileDataRoot);

    public static string LogsRoot => !IsPortable && _stateRoot is { } state
        ? Path.Combine(state, "logs")
        : Path.Combine(ApplicationRoot, "Logs");

    /// <summary>Installed plugin packages shared across local profiles (never executed until approved per profile).</summary>
    public static string PluginsRoot => Path.Combine(ApplicationRoot, "Plugins");

    internal static string PluginDataRootFor(string profileDataRoot, string pluginId) =>
        Path.Combine(profileDataRoot, "PluginData", pluginId);

    internal static string PluginSecretsRootFor(string profileDataRoot) =>
        Path.Combine(MachineRuntimeFor(profileDataRoot), "PluginSecrets");

    internal static void SelectStartupRoot(string? baseDirectory = null) =>
        SelectStartupRoot(baseDirectory ?? AppContext.BaseDirectory, InstalledRoot, null);

    internal static void SelectPlatformRoot(IPlatformPaths paths) =>
        SelectStartupRoot(paths.PackageDirectory, paths.DataDirectory, paths.StateDirectory);

    private static void SelectStartupRoot(string baseDirectory, string installedRoot, string? stateRoot)
    {
        var package = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        _installedRoot = installedRoot;
        _stateRoot = stateRoot;
        var sessionPortable = Environment.GetEnvironmentVariable("LAUNCHLESS_PORTABLE_DIR");
        if (!string.IsNullOrWhiteSpace(sessionPortable))
        {
            var portableDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sessionPortable));
            IsPortable = true;
            PortablePackageRoot = portableDir;
            ApplicationRoot = Path.Combine(portableDir, "Data");
        }
        else
        {
            IsPortable = File.Exists(Path.Combine(package, PortableMarker));
            PortablePackageRoot = IsPortable ? package : null;
            ApplicationRoot = IsPortable ? Path.Combine(package, "Data") : installedRoot;
        }
        _profileDataRoot = _portableRuntimeRoot = null;
    }

    internal static string InstanceSuffix => !IsPortable ? "" : "." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            OperatingSystem.IsWindows() ? ApplicationRoot.ToUpperInvariant() : ApplicationRoot)))[..24];

    internal static FileStream LockPortableRoot(string? machineRoot = null)
    {
        Directory.CreateDirectory(ApplicationRoot);
        if (IsReparsePoint(ApplicationRoot)) throw new IOException(LocalizationServiceMessage("PortableInvalidFolder"));
        var lockFile = Path.Combine(ApplicationRoot, ".launchless.lock");
        if (IsLinkedFile(lockFile)) throw new IOException(LocalizationServiceMessage("PortableInvalidFolder"));
        var stream = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            var identityFile = Path.Combine(ApplicationRoot, ".portable-id");
            if (IsLinkedFile(identityFile)) throw new IOException(LocalizationServiceMessage("PortableInvalidFolder"));
            if (!File.Exists(identityFile)) File.WriteAllText(identityFile, Guid.NewGuid().ToString("N"));
            if (new FileInfo(identityFile).Length > 36 || !Guid.TryParseExact(File.ReadAllText(identityFile).Trim(), "N", out var id))
                throw new IOException(LocalizationServiceMessage("PortableInvalidFolder"));
            _portableRuntimeRoot = Path.Combine(machineRoot ?? _installedRoot, "PortableRuntime", id.ToString("N"));
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal static string MachineRuntimeFor(string dataRoot)
    {
        if (_portableRuntimeRoot is null) return dataRoot;
        var relative = Path.GetRelativePath(ApplicationRoot, dataRoot);
        return FileSystemPaths.IsOutsideRoot(relative)
            ? dataRoot : Path.GetFullPath(Path.Combine(_portableRuntimeRoot, relative));
    }

    internal static string WebProfilesFor(string dataRoot) => Path.Combine(MachineRuntimeFor(dataRoot), "WebProfiles");

    private static string LocalizationServiceMessage(string key) => Services.LocalizationService.TranslateKey(key);

    /// <summary>
    /// Moves an existing pre-rename LauncherLess data folder to LaunchLess on first launch so existing libraries,
    /// profiles, media, and sessions carry over without data loss. Never overwrites existing LaunchLess data.
    /// </summary>
    public static bool MigrateLegacyDataIfNeeded(string? targetRoot = null, string? legacyRoot = null)
    {
        var target = Path.GetFullPath(targetRoot ?? ApplicationRoot);
        var legacy = Path.GetFullPath(legacyRoot ?? LegacyApplicationRoot);
        if (string.Equals(target, legacy, FileSystemPaths.Comparison)) return false;
        if (!Directory.Exists(legacy) || IsReparsePoint(legacy)) return false;

        try
        {
            if (!Directory.Exists(target))
            {
                var parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
                Directory.Move(legacy, target);
                return true;
            }

            if (IsReparsePoint(target) || HasDatabase(target) || !HasDatabase(legacy)) return false;

            var movedAny = false;
            var allMoved = true;
            foreach (var entry in Directory.EnumerateFileSystemEntries(legacy))
            {
                var name = Path.GetFileName(entry);
                var destination = Path.Combine(target, name);
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    allMoved = false;
                    continue;
                }
                try
                {
                    if (Directory.Exists(entry)) Directory.Move(entry, destination);
                    else File.Move(entry, destination);
                    movedAny = true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    allMoved = false;
                    Trace.WriteLine($"Legacy data migration kept {name}: {error.GetType().Name}");
                }
            }
            if (allMoved && !Directory.EnumerateFileSystemEntries(legacy).Any())
            {
                try { Directory.Delete(legacy, recursive: false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return movedAny;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.WriteLine($"Legacy data migration skipped: {error.GetType().Name}");
            return false;
        }
    }

    private static bool HasDatabase(string root) =>
        File.Exists(Path.Combine(root, ProfileDirectory.RegistryFileName))
        || File.Exists(Path.Combine(root, ProfileDirectory.DatabaseFileName));

    private static bool IsReparsePoint(string path)
    {
        if (FileSystemPaths.IsLinuxSystemRootAlias(path)) return false;
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    private static bool IsLinkedFile(string path) =>
        new FileInfo(path).LinkTarget is not null || (File.Exists(path) && IsReparsePoint(path));
}
