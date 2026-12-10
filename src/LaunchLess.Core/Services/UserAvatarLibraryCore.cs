using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LaunchLess.Desktop.Infrastructure;

namespace LaunchLess.Desktop.Services;

/// <summary>An image saved in the shared "Tus imágenes" avatar library, deduplicated by SHA-256 fingerprint.</summary>
public sealed record UserAvatarEntry(
    string Hash,
    string FileName,
    string FullPath,
    string OriginalName,
    bool IsAnimated,
    DateTimeOffset AddedAtUtc);

/// <summary>
/// Cross-platform manager for the user's reusable avatar images ("Tus imágenes"): deduplicated by SHA-256 hash,
/// ordered newest to oldest, with protected deletion whenever any local profile still references the image.
/// </summary>
public static class UserAvatarLibraryCore
{
    public const string SourceHashPreferenceKey = "appearance.avatar.sourceHash";
    private const int MaximumEntries = 120;

    private sealed record StoredEntry(string Hash, string FileName, string OriginalName, bool IsAnimated, DateTimeOffset AddedAtUtc);

    public static string LibraryDirectory(string appDataRoot) =>
        Path.Combine(Path.GetFullPath(appDataRoot), "Avatars", "UserImages");

    private static string IndexPath(string appDataRoot) =>
        Path.Combine(LibraryDirectory(appDataRoot), "index.json");

    public static bool HasGifHeader(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 6 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F'
        && bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') && bytes[5] == (byte)'a';

    /// <summary>Lightweight check for multi-frame GIF files without requiring a platform image decoder.</summary>
    public static bool HasMultipleGifFrames(ReadOnlySpan<byte> bytes)
    {
        if (!HasGifHeader(bytes) || bytes.Length < 14) return false;
        var pos = 13;
        var packed = bytes[10];
        if ((packed & 0x80) != 0)
            pos += 3 * (1 << ((packed & 0x07) + 1));

        var frames = 0;
        while (pos < bytes.Length)
        {
            var block = bytes[pos++];
            if (block == 0x3B) break; // Trailer
            if (block == 0x2C) // Image Descriptor
            {
                frames++;
                if (frames > 1) return true;
                if (pos + 9 > bytes.Length) break;
                var imgPacked = bytes[pos + 8];
                pos += 9;
                if ((imgPacked & 0x80) != 0)
                    pos += 3 * (1 << ((imgPacked & 0x07) + 1));
                if (pos >= bytes.Length) break;
                pos++; // LZW min code size
                pos = SkipSubBlocks(bytes, pos);
            }
            else if (block == 0x21) // Extension
            {
                if (pos >= bytes.Length) break;
                pos++; // label
                pos = SkipSubBlocks(bytes, pos);
            }
            else
            {
                break;
            }
        }
        return false;
    }

    private static int SkipSubBlocks(ReadOnlySpan<byte> bytes, int pos)
    {
        while (pos < bytes.Length)
        {
            var len = bytes[pos++];
            if (len == 0) break;
            pos += len;
        }
        return pos;
    }

    /// <summary>Lists all saved user avatar images ordered newest to oldest.</summary>
    public static IReadOnlyList<UserAvatarEntry> List(string appDataRoot)
    {
        var dir = LibraryDirectory(appDataRoot);
        if (!Directory.Exists(dir)) return [];

        var stored = ReadIndex(appDataRoot);
        var result = new List<UserAvatarEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in stored.OrderByDescending(e => e.AddedAtUtc))
        {
            if (string.IsNullOrWhiteSpace(entry.Hash) || string.IsNullOrWhiteSpace(entry.FileName)) continue;
            if (!seen.Add(entry.Hash)) continue;
            var fullPath = Path.Combine(dir, Path.GetFileName(entry.FileName));
            if (!File.Exists(fullPath)) continue;
            result.Add(new UserAvatarEntry(entry.Hash, Path.GetFileName(entry.FileName), fullPath, entry.OriginalName, entry.IsAnimated, entry.AddedAtUtc));
        }
        return result;
    }

    /// <summary>Adds a file from disk into "Tus imágenes", deduplicating by SHA-256 hash and bumping recency if already present.</summary>
    public static async Task<UserAvatarEntry> AddFileAsync(
        string appDataRoot,
        string sourceFilePath,
        string? originalName = null,
        bool? isAnimatedOverride = null,
        CancellationToken cancellationToken = default)
    {
        var bytes = await File.ReadAllBytesAsync(sourceFilePath, cancellationToken).ConfigureAwait(false);
        var isAnimated = isAnimatedOverride ?? HasMultipleGifFrames(bytes);
        var ext = isAnimated ? ".gif" : NormalizeExtension(Path.GetExtension(sourceFilePath));
        return await AddBytesAsync(appDataRoot, bytes, ext, originalName ?? Path.GetFileName(sourceFilePath), isAnimated, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<UserAvatarEntry> AddBytesAsync(
        string appDataRoot,
        byte[] bytes,
        string extension,
        string originalName,
        bool isAnimated,
        CancellationToken cancellationToken = default)
    {
        var hash = ComputeSha256(bytes);
        var dir = LibraryDirectory(appDataRoot);
        Directory.CreateDirectory(dir);

        var fileName = hash + NormalizeExtension(extension);
        var targetPath = Path.Combine(dir, fileName);
        var now = DateTimeOffset.UtcNow;

        var existing = ReadIndex(appDataRoot).ToList();
        var matchIndex = existing.FindIndex(e => string.Equals(e.Hash, hash, StringComparison.OrdinalIgnoreCase));
        if (matchIndex >= 0 && File.Exists(Path.Combine(dir, Path.GetFileName(existing[matchIndex].FileName))))
        {
            var matched = existing[matchIndex];
            existing[matchIndex] = matched with { AddedAtUtc = now };
            WriteIndex(appDataRoot, existing);
            var existingPath = Path.Combine(dir, Path.GetFileName(matched.FileName));
            return new UserAvatarEntry(matched.Hash, Path.GetFileName(matched.FileName), existingPath, matched.OriginalName, matched.IsAnimated, now);
        }

        var tmp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(tmp, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }

        if (matchIndex >= 0) existing.RemoveAt(matchIndex);
        var displayName = string.IsNullOrWhiteSpace(originalName) ? fileName : originalName;
        existing.Insert(0, new StoredEntry(hash, fileName, displayName, isAnimated, now));
        if (existing.Count > MaximumEntries)
            existing = existing.Take(MaximumEntries).ToList();
        WriteIndex(appDataRoot, existing);

        return new UserAvatarEntry(hash, fileName, targetPath, displayName, isAnimated, now);
    }

    /// <summary>Returns the name of the first profile currently using <paramref name="hash"/>, or null when unused.</summary>
    public static async Task<string?> FindUsingProfileNameAsync(LibraryStore store, string hash, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hash)) return null;
        var profiles = await store.GetLocalProfilesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var profile in profiles)
        {
            var storedHash = await store.GetLocalProfilePreferenceAsync(profile.Id, SourceHashPreferenceKey, cancellationToken).ConfigureAwait(false);
            if (string.Equals(storedHash, hash, StringComparison.OrdinalIgnoreCase))
                return profile.Name;

            if (LocalProfileAvatarStorage.ResolveRelativePath(profile) is not null)
            {
                try
                {
                    var full = LocalProfileAvatarStorage.GetFullPath(store.AppDataRoot, profile);
                    if (File.Exists(full))
                    {
                        var avatarHash = ComputeSha256(await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false));
                        if (string.Equals(avatarHash, hash, StringComparison.OrdinalIgnoreCase))
                            return profile.Name;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            }
        }
        return null;
    }

    /// <summary>Deletes an image from "Tus imágenes" only if no local profile is currently using it.</summary>
    public static async Task<(bool Deleted, string? BlockingProfileName)> TryDeleteAsync(
        LibraryStore store,
        string hash,
        CancellationToken cancellationToken = default)
    {
        var usingProfile = await FindUsingProfileNameAsync(store, hash, cancellationToken).ConfigureAwait(false);
        if (usingProfile is not null)
            return (false, usingProfile);

        var dir = LibraryDirectory(store.AppDataRoot);
        var entries = ReadIndex(store.AppDataRoot).ToList();
        var match = entries.FirstOrDefault(e => string.Equals(e.Hash, hash, StringComparison.OrdinalIgnoreCase));
        if (match is null) return (false, null);

        entries.RemoveAll(e => string.Equals(e.Hash, hash, StringComparison.OrdinalIgnoreCase));
        WriteIndex(store.AppDataRoot, entries);

        try
        {
            var filePath = Path.Combine(dir, Path.GetFileName(match.FileName));
            if (File.Exists(filePath)) File.Delete(filePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        return (true, null);
    }

    public static string ComputeSha256(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string NormalizeExtension(string? ext) => ext?.ToLowerInvariant() switch
    {
        ".gif" => ".gif",
        ".jpg" or ".jpeg" => ".jpg",
        ".webp" => ".webp",
        ".bmp" => ".bmp",
        _ => ".png"
    };

    private static IReadOnlyList<StoredEntry> ReadIndex(string appDataRoot)
    {
        try
        {
            var path = IndexPath(appDataRoot);
            if (!File.Exists(path)) return [];
            return JsonSerializer.Deserialize<List<StoredEntry>>(File.ReadAllText(path, Encoding.UTF8)) ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }

    private static void WriteIndex(string appDataRoot, IReadOnlyList<StoredEntry> entries)
    {
        try
        {
            var path = IndexPath(appDataRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entries), Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
