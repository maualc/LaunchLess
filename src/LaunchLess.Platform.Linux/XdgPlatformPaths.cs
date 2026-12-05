using LaunchLess.Core.Platform;

namespace LaunchLess.Platform.Linux;

public sealed class XdgPlatformPaths : IPlatformPaths
{
    private const string ApplicationDirectory = "launchless";

    private XdgPlatformPaths(string homeDirectory, string baseDirectory, Func<string, string?> environment)
    {
        HomeDirectory = homeDirectory;
        DataHome = AbsolutePath(environment("XDG_DATA_HOME")) ?? Path.Combine(homeDirectory, ".local", "share");
        ConfigDirectory = Under(AbsolutePath(environment("XDG_CONFIG_HOME")) ?? Path.Combine(homeDirectory, ".config"));
        DataDirectory = Under(DataHome);
        CacheDirectory = Under(AbsolutePath(environment("XDG_CACHE_HOME")) ?? Path.Combine(homeDirectory, ".cache"));
        StateDirectory = Under(AbsolutePath(environment("XDG_STATE_HOME")) ?? Path.Combine(homeDirectory, ".local", "state"));
        var runtimeHome = AbsolutePath(environment("XDG_RUNTIME_DIR"));
        RuntimeDirectory = runtimeHome is null ? Path.Combine(StateDirectory, "runtime") : Under(runtimeHome);
        var appImage = AbsolutePath(environment("APPIMAGE"));
        PackageDirectory = appImage is not null && File.Exists(appImage)
            ? Path.GetDirectoryName(appImage)!
            : Path.GetFullPath(baseDirectory);
    }

    public string HomeDirectory { get; }
    public string DataHome { get; }
    public string PackageDirectory { get; }
    public string DataDirectory { get; }
    public string ConfigDirectory { get; }
    public string CacheDirectory { get; }
    public string StateDirectory { get; }
    public string RuntimeDirectory { get; }

    public static XdgPlatformPaths Resolve() =>
        Resolve(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            AppContext.BaseDirectory, Environment.GetEnvironmentVariable);

    internal static XdgPlatformPaths Resolve(string homeDirectory, string baseDirectory, Func<string, string?> environment)
    {
        var home = AbsolutePath(homeDirectory)
            ?? throw new InvalidOperationException("The Linux user home directory is unavailable.");
        return new(home, baseDirectory, environment);
    }

    private static string Under(string root) => Path.Combine(root, ApplicationDirectory);

    private static string? AbsolutePath(string? value) =>
        !string.IsNullOrEmpty(value) && Path.IsPathFullyQualified(value) && !value.Contains('\0')
            ? Path.GetFullPath(value)
            : null;
}
