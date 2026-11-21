using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace LauncherLess.Desktop.Services.Friends;

/// <summary>
/// Keeps the profile pictures of friends in the profile's data folder, named after their address. A picture is downloaded once,
/// only over HTTPS, up to a fixed size and only when its first bytes are those of an image; a picture no friend uses any more
/// is deleted when the list is tidied.
/// </summary>
public sealed class FriendAvatarCache(string folder, HttpClient http)
{
    public const int MaximumBytes = 2 * 1024 * 1024;
    private readonly SemaphoreSlim _downloads = new(4, 4);

    public string Folder { get; } = Path.GetFullPath(folder);

    public static string FileNameFor(string url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant()[..40] + ".img";

    public string PathFor(string url) => Path.Combine(Folder, FileNameFor(url));

    /// <summary>The local picture for an address, downloading it when it is not kept yet; null when it cannot be had.</summary>
    public async Task<string?> EnsureAsync(string? url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0) return null;
        var path = PathFor(uri.AbsoluteUri);
        if (File.Exists(path)) return path;
        await _downloads.WaitAsync(ct);
        try
        {
            if (File.Exists(path)) return path;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token)) > 0)
            {
                if (buffer.Length + read > MaximumBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            var bytes = buffer.ToArray();
            if (!LooksLikeImage(bytes)) return null;
            Directory.CreateDirectory(Folder);
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(staging, bytes, ct);
            File.Move(staging, path, overwrite: true);
            return path;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
            or OperationCanceledException && !ct.IsCancellationRequested)
        { return null; }
        finally { _downloads.Release(); }
    }

    /// <summary>JPEG, PNG, GIF or WebP, read from the first bytes.</summary>
    public static bool LooksLikeImage(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12 && (
            bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF
            || bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })
            || bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F'
            || bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8));

    /// <summary>Deletes the kept pictures that none of <paramref name="inUse"/> refers to.</summary>
    public void RemoveUnused(IEnumerable<string?> inUse)
    {
        if (!Directory.Exists(Folder)) return;
        var keep = new HashSet<string>(inUse.Where(path => !string.IsNullOrWhiteSpace(path)).Select(path => Path.GetFullPath(path!)),
            StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(Folder))
        {
            var name = Path.GetFileName(file);
            var stale = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddHours(-1);
            if (!stale && (!name.EndsWith(".img", StringComparison.OrdinalIgnoreCase) || keep.Contains(Path.GetFullPath(file)))) continue;
            try { File.Delete(file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
