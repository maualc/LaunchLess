using LauncherLess.Desktop.Services.Media;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace LauncherLess.Desktop.Services;

// Keeps the pictures of news articles on disk, one file per address, so Console draws them without asking again. A picture is
// only fetched when the caller asks for it (the media policy decides that), is read with a size limit, and is stored once its
// content has been decoded as an image.
public sealed class NewsImageCache : IDisposable
{
    public const int MaximumImageBytes = 4 * 1024 * 1024;
    public const int MaximumStoredImages = 240;
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaximumAge = TimeSpan.FromDays(21);
    private readonly string _folder;
    private readonly HttpClient _client;
    private readonly bool _ownsClient;
    private readonly SemaphoreSlim _downloads = new(3, 3);
    private int _cleaned;

    public NewsImageCache(string folder, HttpClient? client = null)
    {
        _folder = folder;
        if (client is not null) { _client = client; return; }
        _client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            UseCookies = false
        }) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd("LauncherLess/1.0 (+news pictures)");
        _ownsClient = true;
    }

    public static string DefaultFolder(string databasePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "Media", "News");

    public static string FileNameFor(string imageUrl) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(imageUrl))).ToLowerInvariant();

    // The file for a picture kept already, else null.
    public string? TryGetCached(string? imageUrl)
    {
        if (!NewsFeedService.TryValidateFeedUrl(imageUrl, out var uri)) return null;
        var path = Path.Combine(_folder, FileNameFor(uri.AbsoluteUri) + ".img");
        try { return File.Exists(path) ? path : null; }
        catch (IOException) { return null; }
    }

    public async Task<string?> GetOrDownloadAsync(string? imageUrl, CancellationToken cancellationToken)
    {
        if (!NewsFeedService.TryValidateFeedUrl(imageUrl, out var uri)) return null;
        if (TryGetCached(uri.AbsoluteUri) is { } kept) return kept;
        await _downloads.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetCached(uri.AbsoluteUri) is { } meanwhile) return meanwhile;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(DownloadTimeout);
            var bytes = await ReadBoundedAsync(uri, timeout.Token).ConfigureAwait(false);
            if (bytes is null) return null;
            using (var stream = new MemoryStream(bytes, writable: false)) MediaImageValidator.Validate(stream, cancellationToken);
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, FileNameFor(uri.AbsoluteUri) + ".img");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } }
            if (Interlocked.Exchange(ref _cleaned, 1) == 0) _ = Task.Run(Clean, CancellationToken.None);
            return path;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or NotSupportedException
            or UnauthorizedAccessException or System.Runtime.InteropServices.COMException or ArgumentException)
        { return null; }
        finally { _downloads.Release(); }
    }

    private async Task<byte[]?> ReadBoundedAsync(Uri initial, CancellationToken cancellationToken)
    {
        var uri = initial;
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.Accept.ParseAdd("image/jpeg, image/png, image/gif, image/bmp;q=0.9, */*;q=0.1");
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location is null) return null;
                var next = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                if (!NewsFeedService.TryValidateFeedUrl(next.AbsoluteUri, out var validated)) return null;
                uri = validated;
                continue;
            }
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentLength is > MaximumImageBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > MaximumImageBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        return null;
    }

    // Pictures older than three weeks go, and the newest few hundred stay.
    private void Clean()
    {
        try
        {
            if (!Directory.Exists(_folder)) return;
            var files = new DirectoryInfo(_folder).EnumerateFiles("*.img").OrderByDescending(file => file.LastWriteTimeUtc).ToList();
            for (var index = 0; index < files.Count; index++)
                if (index >= MaximumStoredImages || DateTime.UtcNow - files[index].LastWriteTimeUtc > MaximumAge)
                    try { files[index].Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            foreach (var leftover in new DirectoryInfo(_folder).EnumerateFiles("*.part").Where(file => DateTime.UtcNow - file.LastWriteTimeUtc > TimeSpan.FromHours(1)))
                try { leftover.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        if (_ownsClient) _client.Dispose();
        _downloads.Dispose();
    }
}
