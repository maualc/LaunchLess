namespace LaunchLess.Core.Platform;

public interface IPlatformPaths
{
    string PackageDirectory { get; }
    string DataDirectory { get; }
    string ConfigDirectory { get; }
    string CacheDirectory { get; }
    string StateDirectory { get; }
    string RuntimeDirectory { get; }
}
