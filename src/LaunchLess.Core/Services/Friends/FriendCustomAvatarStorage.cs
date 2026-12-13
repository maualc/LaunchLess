using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Stores and cleans up custom profile pictures assigned to friends in LaunchLess.
/// Files live under the active profile's Media/FriendsCustom directory so they are kept separate
/// from the downloaded platform avatar cache and never pruned by cache cleanup.
/// </summary>
public static class FriendCustomAvatarStorage
{
    public static string FolderFor(LibraryStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var profileRoot = Path.GetDirectoryName(Path.GetFullPath(store.DatabasePath))
            ?? Path.GetFullPath(store.AppDataRoot);
        return Path.Combine(profileRoot, "Media", "FriendsCustom");
    }

    public static async Task<string> SaveBytesAsync(
        LibraryStore store,
        long personId,
        byte[] bytes,
        string extension,
        string? previousPath = null,
        CancellationToken ct = default)
    {
        if (bytes is null || bytes.Length == 0)
            throw new InvalidDataException("Image data is empty.");

        var folder = FolderFor(store);
        Directory.CreateDirectory(folder);

        var normalizedExt = NormalizeExtension(extension);
        var fileName = $"friend-{personId}-{Guid.NewGuid():N}{normalizedExt}";
        var targetPath = Path.Combine(folder, fileName);
        var staging = targetPath + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(staging, bytes, ct).ConfigureAwait(false);
            File.Move(staging, targetPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(staging);
        }

        TryDeleteOwnedFile(folder, previousPath, exceptPath: targetPath);
        return targetPath;
    }

    public static async Task<string> SaveFileAsync(
        LibraryStore store,
        long personId,
        string sourceFilePath,
        string? previousPath = null,
        CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(sourceFilePath, ct).ConfigureAwait(false);
        return await SaveBytesAsync(store, personId, bytes, Path.GetExtension(sourceFilePath), previousPath, ct).ConfigureAwait(false);
    }

    public static void DeleteIfOwned(LibraryStore store, string? customAvatarPath)
    {
        if (string.IsNullOrWhiteSpace(customAvatarPath)) return;
        TryDeleteOwnedFile(FolderFor(store), customAvatarPath, exceptPath: null);
    }

    private static void TryDeleteOwnedFile(string folder, string? candidatePath, string? exceptPath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath)) return;
        try
        {
            var fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var fullCandidate = Path.GetFullPath(candidatePath);
            if (!fullCandidate.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase))
                return;
            if (!string.IsNullOrWhiteSpace(exceptPath)
                && string.Equals(fullCandidate, Path.GetFullPath(exceptPath), StringComparison.OrdinalIgnoreCase))
                return;
            TryDeleteFile(fullCandidate);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string NormalizeExtension(string? ext) => ext?.ToLowerInvariant() switch
    {
        ".gif" => ".gif",
        ".jpg" or ".jpeg" => ".jpg",
        ".webp" => ".webp",
        ".bmp" => ".bmp",
        _ => ".png"
    };
}
