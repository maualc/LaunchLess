namespace LaunchLess.Core.Platform;

public static class FileSystemPaths
{
    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer Comparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsOutsideRoot(string relativePath) =>
        Path.IsPathRooted(relativePath) || relativePath == ".."
        || relativePath.StartsWith("../", StringComparison.Ordinal)
        || relativePath.StartsWith("..\\", StringComparison.Ordinal)
        || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);

    public static bool HasExecuteBits(string path) => !OperatingSystem.IsWindows()
        && (File.GetUnixFileMode(path)
            & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    public static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            if ((mode & UnixFileMode.UserExecute) == 0)
                File.SetUnixFileMode(path, mode | UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    public static void EnsurePrivateDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return;
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode dirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            if (!Directory.Exists(directoryPath))
                Directory.CreateDirectory(directoryPath, dirMode);
            else
            {
                try { File.SetUnixFileMode(directoryPath, dirMode); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
            }
            return;
        }
        Directory.CreateDirectory(directoryPath);
    }

    public static void EnsurePrivateFile(string filePath)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        try
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    public static string ResolveCanonicalPath(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows()) return full;
        try
        {
            if (Directory.Exists(full))
            {
                var target = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null) return Path.GetFullPath(target.FullName);
            }
            else if (File.Exists(full))
            {
                var target = new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true);
                if (target is not null) return Path.GetFullPath(target.FullName);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return full;
    }

    public static bool IsLinuxSystemRootAlias(string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return false;
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return normalized is "/home" or "/var/run" or "/var/lock" or "/bin" or "/sbin" or "/lib" or "/lib64";
    }
}
