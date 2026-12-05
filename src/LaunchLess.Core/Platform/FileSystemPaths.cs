namespace LaunchLess.Core.Platform;

internal static class FileSystemPaths
{
    public static StringComparison Comparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static StringComparer Comparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static bool IsOutsideRoot(string relativePath) =>
        Path.IsPathRooted(relativePath) || relativePath == ".."
        || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
        || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);

    public static bool HasExecuteBits(string path) => !OperatingSystem.IsWindows()
        && (File.GetUnixFileMode(path)
            & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
}
