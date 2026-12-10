using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace LaunchLess.Core.Services.Friends;

/// <summary>
/// Cross-platform disk cache for friend avatar images. Downloads over HTTPS only, validates image magic bytes
/// (JPEG, PNG, GIF, WebP), writes atomically via temporary staging files, and cleans up unreferenced avatars.
/// </summary>
public sealed class CoreFriendAvatarCache : IDisposable
{
    public const int MaximumBytes = 2 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly SemaphoreSlim _downloads = new(4, 4);

    public CoreFriendAvatarCache(string folder, HttpClient? http = null)
    {
        Folder = Path.GetFullPath(folder);
        _http = http ?? new HttpClient(new HttpClientHandler { UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        _ownsHttp = http is null;
    }

    public string Folder { get; }

    public static string FileNameFor(string url) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant()[..40] + ".img";

    public string PathFor(string url) => Path.Combine(Folder, FileNameFor(url));

    public async Task<string?> EnsureAsync(string? url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length > 0)
            return null;

        var path = PathFor(uri.AbsoluteUri);
        if (File.Exists(path))
            return path;

        await _downloads.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path))
                return path;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd(ProductIdentity.UserAgent("Friends"));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaximumBytes)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > MaximumBytes)
                    return null;
                buffer.Write(chunk, 0, read);
            }

            var bytes = buffer.ToArray();
            if (!LooksLikeImage(bytes))
                return null;

            Directory.CreateDirectory(Folder);
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(staging, bytes, ct).ConfigureAwait(false);
                File.Move(staging, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(staging))
                {
                    try { File.Delete(staging); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }

            return path;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
        finally
        {
            _downloads.Release();
        }
    }

    /// <summary>Verifies JPEG, PNG, GIF, or WebP magic headers.</summary>
    public static bool LooksLikeImage(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12 && (
            (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            || bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })
            || (bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F')
            || (bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)));

    public void RemoveUnused(IEnumerable<string?> inUse)
    {
        if (!Directory.Exists(Folder))
            return;

        var keep = new HashSet<string>(
            inUse.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => Path.GetFullPath(p!)),
            StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(Folder))
        {
            var name = Path.GetFileName(file);
            var stale = name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)
                && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddHours(-1);
            if (!stale && (!name.EndsWith(".img", StringComparison.OrdinalIgnoreCase) || keep.Contains(Path.GetFullPath(file))))
                continue;

            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public void Dispose()
    {
        _downloads.Dispose();
        if (_ownsHttp)
            _http.Dispose();
    }
}
