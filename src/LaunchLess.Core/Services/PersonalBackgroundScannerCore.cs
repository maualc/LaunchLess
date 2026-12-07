namespace LaunchLess.Desktop.Services;

/// <summary>An image discovered in the user's personal backgrounds folder ("Tus fondos").</summary>
public sealed record PersonalBackgroundItem(string FullPath, string DisplayName, string FolderLabel, DateTime LastWriteUtc);

/// <summary>
/// Cross-platform recursive scanner for "Tus fondos" with bounded depth (max 4) and item limit (max 1000).
/// </summary>
public static class PersonalBackgroundScannerCore
{
    public const string FolderPreferenceKey = "controller.background.personalFolder";
    public const int DefaultMaxDepth = 4;
    public const int DefaultMaxItems = 1000;
    public const int MaxFullDecodeWidth = 1920;
    public const int MaxFullCacheEntries = 8;
    public const int MaxThumbnailCacheEntries = 96;
    private const long MaxFileBytes = 64L * 1024 * 1024;

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp"
    };

    public static string DefaultFolder(string appDataRoot) =>
        Path.Combine(Path.GetFullPath(appDataRoot), "Backgrounds");

    public static string ResolveFolder(string appDataRoot, string? configuredFolder)
    {
        if (!string.IsNullOrWhiteSpace(configuredFolder))
        {
            try
            {
                var full = Path.GetFullPath(configuredFolder);
                if (Directory.Exists(full)) return full;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException) { }
        }
        return DefaultFolder(appDataRoot);
    }

    public static bool IsSupportedImageFile(string? path) =>
        !string.IsNullOrWhiteSpace(path) && SupportedExtensions.Contains(Path.GetExtension(path));

    public static Task<IReadOnlyList<PersonalBackgroundItem>> ScanAsync(
        string rootFolder,
        int maxDepth = DefaultMaxDepth,
        int maxItems = DefaultMaxItems,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Scan(rootFolder, maxDepth, maxItems, cancellationToken), cancellationToken);

    public static IReadOnlyList<PersonalBackgroundItem> Scan(
        string rootFolder,
        int maxDepth = DefaultMaxDepth,
        int maxItems = DefaultMaxItems,
        CancellationToken cancellationToken = default)
    {
        var results = new List<PersonalBackgroundItem>();
        if (string.IsNullOrWhiteSpace(rootFolder) || !Directory.Exists(rootFolder))
            return results;

        var normalizedRoot = Path.GetFullPath(rootFolder);
        var queue = new Queue<(string Directory, int Depth)>();
        queue.Enqueue((normalizedRoot, 0));

        while (queue.Count > 0 && results.Count < maxItems)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentDir, depth) = queue.Dequeue();

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(currentDir); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { continue; }

            var folderLabel = string.Equals(currentDir, normalizedRoot, StringComparison.OrdinalIgnoreCase)
                ? ""
                : Path.GetRelativePath(normalizedRoot, currentDir);

            foreach (var file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (results.Count >= maxItems) break;
                if (!IsSupportedImageFile(file)) continue;
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length is <= 0 or > MaxFileBytes) continue;
                    results.Add(new PersonalBackgroundItem(
                        info.FullName,
                        Path.GetFileNameWithoutExtension(info.Name),
                        folderLabel,
                        info.LastWriteTimeUtc));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }

            if (depth >= maxDepth || results.Count >= maxItems) continue;

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(currentDir); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { continue; }

            foreach (var sub in subdirs)
            {
                try
                {
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith('.')) continue;
                    var attrs = File.GetAttributes(sub);
                    if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    queue.Enqueue((sub, depth + 1));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }

        results.Sort((a, b) =>
        {
            var cmp = b.LastWriteUtc.CompareTo(a.LastWriteUtc);
            return cmp != 0 ? cmp : StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        });
        return results;
    }
}
