namespace LaunchLess.Desktop.Services.SaveGames;

public static class SavePathSafety
{
    private static StringComparison PathComparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static string NormalizeExistingDirectory(string path, string applicationDataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("A save folder must be an absolute path.", nameof(path));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var root = Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full) ?? string.Empty);
        if ((OperatingSystem.IsWindows() && full.StartsWith(@"\\", StringComparison.Ordinal)) || string.Equals(full, root, PathComparison))
            throw new ArgumentException("Select a local folder below the drive root.", nameof(path));
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(applicationDataRoot));
        if (IsWithin(full, data) || IsWithin(data, full))
            throw new ArgumentException("The save folder must not overlap LaunchLess data.", nameof(path));
        if (!Directory.Exists(full)) throw new DirectoryNotFoundException("The selected save folder is unavailable.");
        EnsureNoReparsePoints(full);
        return full;
    }

    public static void EnsureNoReparsePoints(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (LaunchLess.Core.Platform.FileSystemPaths.IsLinuxSystemRootAlias(current))
                continue;
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Save paths cannot pass through a symbolic link or junction.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    public static string GetSafeChildPath(string root, string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathRooted(relativePath)) throw new InvalidDataException("A save path must be relative.");
        var segments = relativePath.Split(['\\', '/']);
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.')
                || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || segment.Contains(':')))
            throw new InvalidDataException("A save path contains an invalid component.");
        var candidate = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        if (!IsWithin(candidate, root) || string.Equals(Path.TrimEndingDirectorySeparator(candidate), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), PathComparison))
            throw new InvalidDataException("A save path escapes its selected folder.");
        return candidate;
    }

    public static void CreateDirectoriesWithoutReparsePoints(string existingRoot, string destination)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(existingRoot));
        var fullDestination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        EnsureNoReparsePoints(root);
        if (!IsWithin(fullDestination, root))
            throw new InvalidDataException("A directory destination escapes its approved root.");
        if (string.Equals(root, fullDestination, PathComparison)) return;

        var relative = Path.GetRelativePath(root, fullDestination);
        var current = root;
        foreach (var segment in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment is "." or "..") throw new InvalidDataException("A directory destination contains an invalid component.");
            current = Path.Combine(current, segment);
            EnsureNoReparsePoints(current);
            Directory.CreateDirectory(current);
            EnsureNoReparsePoints(current);
        }
    }

    public static bool IsWithin(string candidate, string root)
    {
        var normalizedCandidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (string.Equals(normalizedCandidate, normalizedRoot, PathComparison)) return true;
        var prefix = Path.EndsInDirectorySeparator(normalizedRoot) ? normalizedRoot : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, PathComparison);
    }
}
