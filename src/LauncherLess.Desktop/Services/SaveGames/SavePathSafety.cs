namespace LauncherLess.Desktop.Services.SaveGames;

public static class SavePathSafety
{
    public static string NormalizeExistingDirectory(string path, string applicationDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("A save folder must be an absolute path.", nameof(path));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? string.Empty);
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Select a local folder below the drive root.", nameof(path));
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationDataRoot));
        if (IsWithin(full, data) || IsWithin(data, full))
            throw new ArgumentException("The save folder must not overlap LauncherLess data.", nameof(path));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("The selected save folder is unavailable.");
        for (DirectoryInfo? current = new(full); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Save folders cannot pass through a symbolic link or junction.");
        return full;
    }

    public static bool IsWithin(string candidate, string root)
    {
        var normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return string.Equals(normalizedCandidate, normalizedRoot, StringComparison.OrdinalIgnoreCase)
            || normalizedCandidate.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || normalizedCandidate.StartsWith(normalizedRoot + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
